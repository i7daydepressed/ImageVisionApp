using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using OpenCvSharp;

namespace ImageVisionApp.Services;

internal enum CameraPermission { NotDetermined, Restricted, Denied, Authorized }

internal interface IFaceCameraPermission {
    CameraPermission Read();
    void Request();
}

internal interface IFaceCameraReader : IDisposable {
    CameraRead Read(long maximumFrameBytes);
}

internal readonly record struct CameraRead(VideoEditorFrame? Pixels, bool BudgetBlocked = false);
internal readonly record struct CameraPreviewFrame(long Number, long ReceivedAt, VideoEditorFrame Pixels);

internal sealed class FaceCameraSession {
    // учитываем четыре кадра входа и передачи, а также две нативные копии преобразования
    internal const int PreviewBufferCount = 6;
    private static readonly TimeSpan MissingFramesTimeout = TimeSpan.FromSeconds(3);
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    private CameraPreviewFrame? latest;
    private bool retired;
    private long maximumFrameBytes;
    private string notice = "Проверяем доступ к камере…";
    private long received;

    internal Task Completion { get; }
    internal string Notice => Volatile.Read(ref notice);
    internal long Received => Interlocked.Read(ref received);

    // меняем предел следующей копии без повторного открытия устройства
    internal void SetBudget(long bytes) {
        long limit = bytes / PreviewBufferCount;
        if (Interlocked.Exchange(ref maximumFrameBytes, limit) == limit) {
            return;
        }
        lock (gate) {
            if (latest is { } frame && VideoEditorFrame.GetBufferBytes(frame.Pixels.Size) > limit) {
                frame.Pixels.Dispose();
                latest = null;
            }
        }
    }

    // разрешение и чтение принадлежат одному отменяемому сеансу
    internal FaceCameraSession(IFaceCameraPermission permission, Func<IFaceCameraReader> open, long budgetBytes) {
        SetBudget(budgetBytes);
        Completion = RunAsync(permission, open);
    }

    // штатный сеанс использует те же AVFoundation и OpenCvSharp, что прошли пробу 067
    internal static FaceCameraSession Start(long budgetBytes) => new(new MacFaceCameraPermission(),
        () => new OpenCvFaceCameraReader(), budgetBytes);

    // передаем самый новый кадр вместе с его номером, не оставляя копию у захвата
    internal CameraPreviewFrame? TakeLatest() {
        lock (gate) {
            CameraPreviewFrame? frame = latest;
            latest = null;
            return frame;
        }
    }

    // сразу снимаем право выдачи, нативный читатель сам освобождает устройство
    internal void Stop() {
        lock (gate) {
            if (retired) {
                return;
            }
            retired = true;
            latest?.Pixels.Dispose();
            latest = null;
            stopping.Cancel();
        }
    }

    // поздний ответ macOS после отмены не запускает захват, отказ оставляет файл доступным
    private async Task RunAsync(IFaceCameraPermission permission, Func<IFaceCameraReader> open) {
        CancellationToken token = stopping.Token;
        try {
            CameraPermission state = permission.Read();
            if (state == CameraPermission.NotDetermined) {
                Volatile.Write(ref notice, "Ожидаем разрешения macOS…");
                permission.Request();
                do {
                    await Task.Delay(100, token).ConfigureAwait(false);
                    state = permission.Read();
                } while (state == CameraPermission.NotDetermined);
            }
            token.ThrowIfCancellationRequested();
            if (state != CameraPermission.Authorized) {
                Volatile.Write(ref notice, state == CameraPermission.Restricted
                    ? "Доступ к камере ограничен настройками macOS."
                    : "Доступ к камере запрещен. Проверьте разрешение в настройках macOS.");
                return;
            }
            Volatile.Write(ref notice, "Открываем камеру…");
            await Task.Run(() => ReadFrames(open, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
        }
        catch (Exception error) {
            if (!token.IsCancellationRequested) {
                Volatile.Write(ref notice, error is DllNotFoundException or EntryPointNotFoundException or
                    BadImageFormatException or TypeInitializationException
                    ? "Не удалось загрузить AVFoundation через OpenCvSharp. Проверьте сборку ImageVisionApp.app."
                    : error.Message);
            }
        }
        finally {
            lock (gate) {
                retired = true;
                latest?.Pixels.Dispose();
                latest = null;
                stopping.Dispose();
            }
        }
    }

    // открываем, читаем и закрываем устройство на одном рабочем потоке
    private void ReadFrames(Func<IFaceCameraReader> open, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        using IFaceCameraReader source = open();
        Volatile.Write(ref notice, "Ожидаем первый кадр камеры…");
        Stopwatch sinceFrame = Stopwatch.StartNew();
        while (!token.IsCancellationRequested) {
            CameraRead read = source.Read(Interlocked.Read(ref maximumFrameBytes));
            if (read.Pixels is { } pixels) {
                sinceFrame.Restart();
                Publish(pixels);
            }
            else if (!token.IsCancellationRequested && read.BudgetBlocked) {
                sinceFrame.Restart();
                Volatile.Write(ref notice, "Бюджета буферов «Лиц» недостаточно для кадра камеры.");
            }
            else if (!token.IsCancellationRequested && sinceFrame.Elapsed >= MissingFramesTimeout) {
                throw new InvalidOperationException("Камера перестала передавать кадры.");
            }
            else {
                token.WaitHandle.WaitOne(15);
            }
        }
    }

    // при замене сразу освобождаем предыдущий кадр и не публикуем после команды остановки
    private void Publish(VideoEditorFrame pixels) {
        lock (gate) {
            if (retired || VideoEditorFrame.GetBufferBytes(pixels.Size) > Interlocked.Read(ref maximumFrameBytes)) {
                pixels.Dispose();
                return;
            }
            latest?.Pixels.Dispose();
            latest = new(Interlocked.Increment(ref received), Environment.TickCount64, pixels);
            Volatile.Write(ref notice, "");
        }
    }
}

internal sealed class MacFaceCameraPermission : IFaceCameraPermission {
    private const string Bridge = "libImageVisionCameraAuth.dylib";
    private const string BundleRequired = "Для доступа к камере запустите собранное приложение ImageVisionApp.app.";

    // проверяем описание в фактическом хосте до обращения к системному разрешению
    public CameraPermission Read() {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) {
            throw new PlatformNotSupportedException("Камера доступна в сборке ImageVisionApp для macOS arm64.");
        }
        try {
            if (HasUsageDescription() == 0) {
                throw new InvalidOperationException(BundleRequired);
            }
            return (CameraPermission)GetStatus();
        }
        catch (Exception error) when (IsBridgeError(error)) {
            throw new InvalidOperationException(BundleRequired, error);
        }
    }

    // запрос macOS не задерживает поток и не открывает устройство
    public void Request() {
        try {
            RequestAccess();
        }
        catch (Exception error) when (IsBridgeError(error)) {
            throw new InvalidOperationException(BundleRequired, error);
        }
    }

    // отсутствие любой из функций означает, что используется неподходящий мост
    private static bool IsBridgeError(Exception error) =>
        error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    // ключ читается из основного .app, которому macOS выдаст разрешение
    [DllImport(Bridge, EntryPoint = "iva_camera_has_usage_description")]
    private static extern int HasUsageDescription();

    // получаем текущее решение для видеокамеры без микрофона
    [DllImport(Bridge, EntryPoint = "iva_camera_status")]
    private static extern int GetStatus();

    // система завершает запрос самостоятельно, отмена в приложении снимает ожидание
    [DllImport(Bridge, EntryPoint = "iva_camera_request")]
    private static extern void RequestAccess();
}

internal sealed class OpenCvFaceCameraReader : IFaceCameraReader {
    private readonly VideoCapture camera = new();
    private readonly Mat raw = new();
    private Mat? reduced;
    private Mat? bgra;

    // выбираем первую камеру через проверенный backend, без автоматического запасного backend
    public OpenCvFaceCameraReader() {
        try {
            if (!camera.Open(0, VideoCaptureAPIs.AVFOUNDATION)) {
                throw new InvalidOperationException("Камера недоступна или занята. AVFoundation не открыл устройство.");
            }
        }
        catch {
            Dispose();
            throw;
        }
    }

    // ограничиваем размер показа и проверяем бюджет до копирования кадра в управляемую память
    public CameraRead Read(long maximumFrameBytes) {
        if (!camera.Read(raw) || raw.Empty()) {
            return default;
        }
        PixelSize size = VideoPreviewDimensions.Fit(new(raw.Width, raw.Height));
        if (VideoEditorFrame.GetBufferBytes(size) > maximumFrameBytes) {
            ClearConversionBuffers();
            return new(null, BudgetBlocked: true);
        }
        Mat input = raw;
        if (size.Width != raw.Width || size.Height != raw.Height) {
            input = reduced ??= new Mat();
            Cv2.Resize(raw, input, new OpenCvSharp.Size(size.Width, size.Height), interpolation: InterpolationFlags.Area);
        }
        else if (reduced is not null) {
            reduced.Dispose();
            reduced = null;
        }
        Mat output = bgra ??= new Mat();
        Cv2.CvtColor(input, output, ColorConversionCodes.BGR2BGRA);
        return new(VideoEditorFrame.CopyBgra(output.Data, checked((int)output.Step()), size));
    }

    // выходим из чтения прежде, чем освобождаем нативные буферы и устройство
    public void Dispose() {
        camera.Dispose();
        ClearConversionBuffers();
        raw.Dispose();
    }

    // освобождаем явные копии при нехватке места, новое значение лимита не переоткрывает устройство
    private void ClearConversionBuffers() {
        bgra?.Dispose();
        bgra = null;
        reduced?.Dispose();
        reduced = null;
    }
}
