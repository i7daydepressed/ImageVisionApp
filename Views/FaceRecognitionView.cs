using System;
using System.ComponentModel;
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
using Avalonia.Threading;
using ImageVisionApp.Models;
using ImageVisionApp.Services;
using ImageVisionApp.ViewModels;

namespace ImageVisionApp.Views;

internal sealed partial class FaceRecognitionView : UserControl {
    private readonly TabStrip tabs = new() { ItemsSource = new[] { "Вход", "Результат" }, SelectedIndex = 0,
        HorizontalAlignment = HorizontalAlignment.Left };
    private readonly VideoPreviewImage input = new() { Stretch = Stretch.Uniform };
    private readonly VideoPreviewImage unprocessed = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock inputEmpty = new() {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap
    };
    private readonly FaceRecognitionPreview preview = new() { ClipToBounds = true };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock highlightStatus = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Border inputPane;
    private readonly Border resultPane;

    private MainViewModel? model;
    private MediaDocument? observedDocument;
    private FaceVideoWork? observedWork;
    private FaceVideoPreview? submitted;
    private readonly List<Task> liveJobs = [];
    private CancellationTokenSource? liveStop;
    private Task? capacityWait;
    private bool active;
    private bool closing;
    private bool refreshQueued;
    private bool previewHasNoResult = true;
    private bool presentingPrepared;
    private long issued;
    private long shown;

    public bool ShowsResult => tabs.SelectedIndex == 1;
    public bool HasWork => !photoDecode.IsCompleted || !photoRecognition.IsCompleted || !profileOptionsRead.IsCompleted ||
        HasCameraWork || liveJobs.Exists(task => !task.IsCompleted) || model?.HasFaceVideoWork == true;

    // располагаем предпросмотр лиц и переходы к другим разделам в одной вкладке
    public FaceRecognitionView(Button openDatabase, Button openBanknotes) {
        AutomationProperties.SetName(input, "Исходный кадр «Лиц»");
        AutomationProperties.SetName(unprocessed, "Оригинал без обработки");
        AutomationProperties.SetName(preview, "Кадр распознавания");
        inputPane = CreatePreviewPane(new Grid { Children = { input, inputEmpty } });
        resultPane = CreatePreviewPane(new Grid { Children = { preview, unprocessed } });
        inputPane.PointerPressed += (_, _) => inputPane.Focus();
        resultPane.PointerPressed += (_, _) => resultPane.Focus();
        StackPanel sections = new() {
            Orientation = Orientation.Horizontal, Spacing = 8, Children = { openDatabase, openBanknotes }
        };
        // переносим кнопки при узком окне и держим оба перехода рядом
        WrapPanel actions = new() {
            HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 4,
            Children = { cameraAction, cameraSaveFrame, sections }
        };
        Grid header = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, Children = { tabs, actions } };
        Grid.SetColumn(actions, 1);
        cameraAction.Click += (_, _) => ToggleCamera();
        cameraSaveFrame.Click += (_, _) => CameraPhotoRequested?.Invoke();
        cameraClock.Tick += (_, _) => ReadCameraTick();
        Grid previews = new() { Children = { inputPane, resultPane } };
        Grid layout = new() { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 8,
            Children = { new StackPanel { Spacing = 4, Children = { header, cameraNotice } } } };
        Grid.SetRow(previews, 1);
        layout.Children.Add(previews);
        Grid feedback = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8,
            Children = { new StackPanel { Spacing = 3, Children = { status, highlightStatus } }, savePhoto } };
        Grid.SetColumn(savePhoto, 1);
        savePhoto.Click += (_, _) => SavePhotoRequested?.Invoke();
        Grid.SetRow(feedback, 2);
        layout.Children.Add(feedback);
        Grid workspace = new() { ColumnDefinitions = new ColumnDefinitions("305,*"), ColumnSpacing = 12,
            Margin = new Thickness(12), Children = { CreateMethodsCard() } };
        Grid.SetColumn(layout, 1);
        workspace.Children.Add(layout);
        Content = workspace;
        tabs.SelectionChanged += (_, args) => {
            if (ReferenceEquals(args.Source, tabs)) {
                UpdateVisiblePane();
                if (!ShowsResult) {
                    ClearResult();
                }
                UpdateInput();
                SyncVideoMode();
                QueueRefresh();
            }
        };
        UpdateVisiblePane();
    }

    // фон и поля одинаковы для двух вариантов общего предпросмотра
    private static Border CreatePreviewPane(Control content) => new() {
        Background = new SolidColorBrush(Color.Parse("#181818")), Padding = new Thickness(10), Child = content,
        Focusable = true
    };

    // отписываемся от прежнего окна и аннулируем его результаты
    public void UseModel(MainViewModel? next) {
        if (ReferenceEquals(model, next)) {
            return;
        }
        bool wasActive = active;
        Deactivate();
        model = next;
        if (wasActive) {
            Activate();
        }
    }

    // слушаем только общий документ и общий предпросмотр текущего окна
    public void Activate() {
        if (active || closing) {
            return;
        }
        active = true;
        if (model is not null) {
            observedDocument = model.CurrentDocument;
            model.PropertyChanged += OnMediaChanged;
        }
        UpdateInput();
        RefreshHighlightProfiles();
        QueueRefresh();
    }

    // забираем старые пиксели и модели при уходе, оставляя позицию общему плееру
    public void Deactivate() {
        if (!active) {
            return;
        }
        active = false;
        cameraSaveStop?.Cancel();
        EndCamera();
        if (model is not null) {
            model.PropertyChanged -= OnMediaChanged;
        }
        input.Source = null;
        unprocessed.Source = null;
        ClearResult();
        ClearPhotoInput();
        ClearHighlightProfiles();
        observedDocument = null;
        observedWork = null;
        SyncVideoMode();
    }

    // запрещаем новый вход и дожидаемся захваченных кадров и освобождения моделей
    public async Task StopAsync() {
        closing = true;
        Deactivate();
        await Task.WhenAll(Task.WhenAll(liveJobs), photoDecode, photoRecognition, profileOptionsRead,
            cameraRetirement, cameraFrameSave);
        if (model is not null) {
            await model.DrainFaceVideoWorkAsync();
        }
    }

    // подготовленную пару передаем синхронно, живой кадр забираем после общей публикации
    private void OnMediaChanged(object? sender, PropertyChangedEventArgs args) {
        if (!ReferenceEquals(observedDocument, model?.CurrentDocument)) {
            observedDocument = model?.CurrentDocument;
            cameraSaveStop?.Cancel();
            EndCamera();
            ClearResult();
            ClearPhotoInput();
        }
        switch (args.PropertyName) {
            case nameof(MainViewModel.PreparedFaceVideo):
                if (!PresentPrepared()) {
                    ClearPreparedPreview();
                }
                break;
            case nameof(MainViewModel.CurrentDocument):
            case nameof(MainViewModel.OriginalImage):
            case nameof(MainViewModel.VideoPreviewFrame):
            case nameof(MainViewModel.VideoPreviewRevision):
                UpdateInput();
                if (model?.PreparedFaceVideo is null) {
                    ClearPreparedPreview();
                }
                break;
            case nameof(MainViewModel.CurrentFaceVideoWork):
                if (CameraActive) {
                    SyncCameraWork();
                }
                UpdateVideoOwner();
                break;
            case nameof(MainViewModel.PlaybackStatus):
            case nameof(MainViewModel.IsVideoEditorSourceReady):
            case nameof(MainViewModel.VideoEditorSourceNotice):
                break;
            default:
                return;
        }
        RefreshSaveAvailability();
        QueueRefresh();
    }

    // общий bitmap остается у медиаконтейнера, его ревизия обновляет отображение
    private void UpdateInput() {
        input.Source = CameraActive ? cameraBitmap : model?.CurrentDocument?.Kind switch {
            MediaKind.Image => orientedPhoto ?? model.OriginalImage,
            MediaKind.Video => model.VideoPreviewFrame,
            _ => null
        };
        int revision = CameraActive ? cameraRevision : model?.VideoPreviewRevision ?? 0;
        input.SetValue(VideoPreviewImage.RevisionProperty, revision);
        unprocessed.Source = ShowsResult && !preview.IsVisible ? input.Source : null;
        unprocessed.SetValue(VideoPreviewImage.RevisionProperty, revision);
        inputEmpty.IsVisible = input.Source is null;
        inputEmpty.Text = CameraActive ? "Ожидаем кадр камеры…" : model?.CurrentDocument?.Kind == MediaKind.Video
            ? model.VideoEditorSourceNotice ?? "Ожидаем видеокадр" : "Откройте фото или видео";
        UpdateCameraSaveAvailability();
        RefreshSaveAvailability();
    }

    // переключаем просмотр, скрывая статус распознавания при показе входа
    private void UpdateVisiblePane() {
        inputPane.IsVisible = !ShowsResult;
        resultPane.IsVisible = ShowsResult;
        preview.IsVisible = InferenceMode is not null && (!CameraActive || !previewHasNoResult);
        unprocessed.IsVisible = !preview.IsVisible;
        status.IsVisible = ShowsResult && !string.IsNullOrEmpty(status.Text);
        highlightStatus.IsVisible = ShowsResult && !string.IsNullOrEmpty(highlightStatus.Text);
        RefreshSaveAvailability();
    }

    // объединяем события пикселей, штампа и шкалы в один проход после общего тика
    private void QueueRefresh() {
        if (!active || refreshQueued) {
            return;
        }
        refreshQueued = true;
        Dispatcher.UIThread.Post(() => {
            refreshQueued = false;
            RefreshRecognition();
        });
    }

    // при нехватке рабочего места живой режим оставляет следующий шанс последнему кадру
    private void RefreshRecognition() {
        liveJobs.RemoveAll(task => task.IsCompleted);
        if (!active || model is not { } media) {
            return;
        }
        if (CameraActive) {
            SyncCameraWork();
            return;
        }
        RefreshPhotoInput(media);
        if (!ShowsResult) {
            return;
        }
        SyncVideoMode();
        UpdateVideoOwner();
        if (InferenceMode is not { } mode) {
            SetStatus(input.Source is null ? inputEmpty.Text ?? "" : "");
            UpdateHighlightStatus(null);
            return;
        }
        if (media.CurrentDocument is { Kind: MediaKind.Image } photo) {
            RefreshPhotoRecognition(photo, mode);
            return;
        }
        if (PresentPrepared()) {
            return;
        }
        if (media.CurrentDocument is not { Kind: MediaKind.Video }) {
            SetStatus("Откройте фото или видео");
            return;
        }
        if (media.IsFaceVideoPrepared || media.ReadFaceVideoPreview() is not { } current) {
            ClearResult();
            media.ResolveFacePreviewAfterLivePause();
            SetStatus(media.VideoEditorSourceNotice ?? "Ожидаем видеокадр…");
            return;
        }
        if (submitted is { } previous && (!previous.SameRun(current) ||
            !current.IsPlaying && !previous.SameFrame(current))) {
            ClearResult();
        }
        if (observedWork is not { } worker || submitted is { } same && same.SameFrame(current)) {
            return;
        }
        if (worker.WorkerCapacity(current.Bitmap.PixelSize, live: true) == 0) {
            ClearResult();
            SetStatus(FaceVideoWork.BudgetError);
            return;
        }
        FaceVideoLease? lease = worker.TryReserve(current.Bitmap.PixelSize, live: true, out Task available);
        if (lease is null) {
            if (capacityWait is null || capacityWait.IsCompleted) {
                liveStop ??= new CancellationTokenSource();
                capacityWait = NotifyCapacityAsync(available, liveStop.Token);
            }
            return;
        }
        submitted = current;
        if (previewHasNoResult) {
            SetStatus("Распознаем кадр…");
        }
        try {
            long acceptedAt = Environment.TickCount64;
            VideoEditorFrame pixels = VideoEditorFrame.Capture(current.Bitmap);
            liveStop ??= new CancellationTokenSource();
            liveJobs.Add(RecognizeAsync(current, pixels, worker, lease, ++issued, acceptedAt, liveStop.Token));
        }
        catch (Exception error) {
            lease.Dispose();
            SetStatus($"Не удалось получить кадр. {error.Message}");
        }
    }

    // общий подготовитель выдает immutable bitmap и метаданные одного физического кадра
    private bool PresentPrepared() {
        if (!active || CameraActive || !ShowsResult || InferenceMode is null) {
            return false;
        }
        if (model?.PreparedFaceVideo is not { } prepared) {
            return false;
        }
        if (submitted is not null) {
            ClearResult();
        }
        preview.ShowBitmap(prepared.Bitmap, prepared.Result);
        shownLive = null;
        presentingPrepared = true;
        previewHasNoResult = false;
        ShowResultStatus(prepared.Result);
        return true;
    }

    // выдаем только более новый завершенный кадр в том же запуске
    private async Task RecognizeAsync(FaceVideoPreview frame, VideoEditorFrame pixels, FaceVideoWork worker,
        FaceVideoLease lease, long sequence, long acceptedAt, CancellationToken token) {
        using (lease)
        using (pixels) {
            try {
                var recognized = await Task.Run(() => {
                    FaceVideoResult result = worker.Process(pixels, token, out FaceImage? image);
                    return (Result: result, Image: image);
                }, token);
                if (sequence <= shown || !IsCurrent(frame, worker, token)) {
                    return;
                }
                shown = sequence;
                if (recognized.Image is { } image) {
                    preview.ShowImage(image, recognized.Result);
                    shownLive = (frame, worker);
                    previewHasNoResult = false;
                    worker.Budget.Presented(acceptedAt);
                }
                ShowResultStatus(recognized.Result);
                lease.Finish(recognized.Result.Delay);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) {
            }
            catch (Exception error) {
                if (IsCurrent(frame, worker, token)) {
                    SetStatus($"Не удалось обработать кадр. {error.Message}");
                }
            }
            finally {
                QueueRefresh();
            }
        }
    }

    // живой результат отстает только в пределах текущей команды и текущего каталога
    private bool IsCurrent(FaceVideoPreview frame, FaceVideoWork worker, CancellationToken token) =>
        active && !CameraActive && ShowsResult && InferenceMode is not null && !token.IsCancellationRequested &&
        ReferenceEquals(worker, model?.CurrentFaceVideoWork) && model?.PreparedFaceVideo is null &&
        model?.ReadFaceVideoPreview() is { } current && frame.SameRun(current) &&
        (current.IsPlaying || frame.SameFrame(current));

    // снимаем картинку и отменяем уже взятые работы при смене контекста
    private void ClearResult() {
        Task wake = capacityWait ?? Task.CompletedTask;
        capacityWait = null;
        if (liveStop is { } ending) {
            liveStop = null;
            ending.Cancel();
            _ = DisposeStopAsync(Task.WhenAll(Task.WhenAll(liveJobs), wake), ending);
        }
        submitted = null;
        shownLive = null;
        photoRecognitionRequested = false;
        stopPhotoRecognition?.Cancel();
        preview.ShowBitmap(null);
        previewHasNoResult = true;
        presentingPrepared = false;
        SetStatus("");
        UpdateHighlightStatus(null);
        RefreshSaveAvailability();
    }

    // отвязываем общий bitmap до освобождения или замены его владельцем
    private void ClearPreparedPreview() {
        if (presentingPrepared) {
            preview.ShowBitmap(null);
            previewHasNoResult = true;
            presentingPrepared = false;
            RefreshSaveAvailability();
        }
    }

    // параметры действуют только для активного результата, вход и база не занимают моделей
    private void SyncVideoMode() {
        model?.SetFaceVideoMode(active && ShowsResult && !CameraActive ? InferenceMode : null);
        if (CameraActive) {
            SyncCameraWork();
        }
    }

    // при отзыве владельца сразу снимаем метаданные и заимствованный кадр
    private void UpdateVideoOwner() {
        FaceVideoWork? current = model?.CurrentFaceVideoWork;
        if (!ReferenceEquals(observedWork, current)) {
            ClearResult();
            observedWork = current;
        }
    }

    // просыпаемся по освобождению буфера, без очереди кадров и ожидания таймера
    private async Task NotifyCapacityAsync(Task available, CancellationToken token) {
        try {
            await available.WaitAsync(token);
            QueueRefresh();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
        }
    }

    // регистрация рабочего токена еще возможна до фактического возврата всех задач
    private static async Task DisposeStopAsync(Task workers, CancellationTokenSource stop) {
        try {
            await workers.ConfigureAwait(false);
        }
        finally {
            stop.Dispose();
        }
    }

    // сообщение общего метода не скрывает то, что у подсветки могло не получиться
    private void ShowResultStatus(FaceVideoResult result) {
        bool withProfiles = methodEnabled && recognitionMode == FaceRecognitionMode.WithProfiles;
        string message = result switch {
            { Error: { } error } => error,
            { ProfileError: { } error } when withProfiles => $"Не удалось распознать лица. {error}",
            { Faces.Count: 0 } => "Лицо не найдено",
            { EmptyCatalogue: true } when withProfiles => "База пуста",
            _ => ""
        };
        SetStatus(message);
        UpdateHighlightStatus(result);
        RefreshSaveAvailability();
    }

    // пустой выбор, отсутствие совпадений и ошибка профилей сообщаются отдельно от детекции
    private void UpdateHighlightStatus(FaceVideoResult? result) {
        FaceRecognitionAppearance appearance = preview.Appearance;
        bool withProfiles = methodEnabled && recognitionMode == FaceRecognitionMode.WithProfiles;
        string message = appearance.HighlightEnabled ? result switch {
            _ when appearance.HighlightedProfiles.Count == 0 => "Выберите профили для подсветки.",
            { ProfileError: { } error } when !withProfiles => $"Подсветка недоступна. {error}",
            { EmptyCatalogue: true, Faces.Count: > 0 } when !withProfiles => "База пуста",
            { Error: null, ProfileError: null, EmptyCatalogue: false, Faces.Count: > 0 }
                when !result.Faces.Any(appearance.IsHighlighted) => "Совпадений с выбранными профилями нет",
            _ => ""
        } : "";
        highlightStatus.Text = message;
        highlightStatus.IsVisible = ShowsResult && message.Length > 0;
    }

    // текст пустого состояния объявляется только в выбранном представлении
    private void SetStatus(string message) {
        status.Text = message;
        status.IsVisible = ShowsResult && message.Length > 0;
    }
}
