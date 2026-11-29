using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using ImageVisionApp.Models;
using OpenCvSharp;

namespace ImageVisionApp.Services;

internal enum FaceRecognitionMode { DetectOnly, WithProfiles }

internal sealed record FaceRecognitionMatch(FaceProfile? Profile, double? BestScore, double? NextScore);
internal sealed record RecognizedFace(FaceBounds Bounds, FaceRecognitionMatch Match);
internal sealed record FaceRecognitionFrame(FaceImage Image, IReadOnlyList<RecognizedFace> Faces, bool EmptyCatalogue,
    bool ShowLabels, string? ProfileError);

internal sealed record FaceRecognitionSource(FaceWorkspacePaths Paths, IReadOnlyList<FaceProfile>? Catalogue, string? ProfileError) {
    // читаем полный каталог один раз, а при ошибке оставляем данные для запуска YuNet
    public static FaceRecognitionSource Read(FaceRecognitionMode mode) {
        FaceWorkspacePaths paths = FaceWorkspacePaths.Resolve(AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable(FaceWorkspacePaths.RootVariable));
        if (mode == FaceRecognitionMode.DetectOnly) {
            return new(paths, null, null);
        }
        try {
            return new(paths, ReadCatalogue(paths), null);
        }
        catch (InvalidOperationException error) {
            return new(paths, null, error.Message);
        }
    }

    // для списка настроек получаем снимок без моделей и передаем ошибку чтения
    internal static IReadOnlyList<FaceProfile> LoadCatalogue() {
        FaceWorkspacePaths paths = FaceWorkspacePaths.Resolve(AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable(FaceWorkspacePaths.RootVariable));
        return ReadCatalogue(paths);
    }

    // каждый работник получает одну рабочую модель, при недоступном SFace сохраняем только детекцию
    public FaceRecognitionService CreateEngine(CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (Catalogue is not null) {
            try {
                return new(Paths.CreatePipeline(), Catalogue);
            }
            catch (InvalidOperationException error) when (!token.IsCancellationRequested) {
                return new(Paths.CreatePipeline(FaceRecognitionMode.DetectOnly), null, error.Message);
            }
        }
        return new(Paths.CreatePipeline(FaceRecognitionMode.DetectOnly), null, ProfileError);
    }

    // проверяем схему и отделяем ошибку доступа к каталогу от ошибок моделей
    private static IReadOnlyList<FaceProfile> ReadCatalogue(FaceWorkspacePaths paths) {
        try {
            return new FaceProfileStore(paths.CheckoutRoot).Load();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) {
            throw new InvalidOperationException($"База лиц недоступна. {error.Message}", error);
        }
    }
}

internal sealed class FaceRecognitionService(FacePipelineService pipeline, IReadOnlyList<FaceProfile>? profiles,
    string? profileError = null) : IDisposable {
    internal const double AcceptanceThreshold = 0.363;

    // рамки принадлежат одному входу, а признаки и подписи нужны только при работе с профилями
    public FaceRecognitionFrame Recognize(FaceImage image, CancellationToken token) {
        FaceDetectionResult detection = pipeline.Detect(image, token);
        var faces = new RecognizedFace[detection.Faces.Count];
        for (int index = 0; index < faces.Length; index++) {
            token.ThrowIfCancellationRequested();
            FaceRecognitionMatch match = new(null, null, null);
            if (profiles is { Count: > 0 }) {
                try {
                    match = Match(pipeline.ExtractEmbedding(detection, index, token), profiles, token);
                }
                catch (InvalidDataException) {
                    // неудачное выравнивание оставляет рамку неизвестной, остальные лица еще пригодны
                }
            }
            faces[index] = new RecognizedFace(detection.Faces[index].Bounds, match);
        }
        return new FaceRecognitionFrame(image, Array.AsReadOnly(faces), profiles is { Count: 0 }, profiles is not null, profileError);
    }

    // берем максимум по образцам каждого профиля и отклоняем ничью между разными ID
    internal static FaceRecognitionMatch Match(FaceEmbedding embedding, IReadOnlyList<FaceProfile> catalogue,
        CancellationToken token) {
        if (embedding.PipelineVersion != FacePipelineService.PipelineVersion) {
            throw new ArgumentException("Версия признаков несовместима с базой лиц.", nameof(embedding));
        }

        FaceProfile? best = null;
        double bestScore = double.NegativeInfinity;
        double nextScore = double.NegativeInfinity;
        foreach (FaceProfile profile in catalogue) {
            double score = double.NegativeInfinity;
            foreach (FaceProfileSample sample in profile.Samples) {
                token.ThrowIfCancellationRequested();
                score = Math.Max(score, Cosine(embedding.Values, sample.Values));
            }
            if (score > bestScore) {
                best = profile;
                nextScore = bestScore;
                bestScore = score;
            }
            else {
                nextScore = Math.Max(nextScore, score);
            }
        }
        return new FaceRecognitionMatch(bestScore >= AcceptanceThreshold && bestScore > nextScore ? best : null,
            double.IsFinite(bestScore) ? bestScore : null, double.IsFinite(nextScore) ? nextScore : null);
    }

    // отбрасываем четвертый байт плотного кадра VLC, а остальные каналы оставляем на своих местах
    internal static FaceImage CopyVideoImage(VideoEditorFrame frame, CancellationToken token) {
        ReadOnlySpan<byte> bgra = frame.Bgra.Span;
        int width = frame.Size.Width;
        int height = frame.Size.Height;
        byte[] bgr = new byte[FaceImage.GetBgr8Length(width, height)];
        int input = 0;
        int output = 0;
        for (int y = 0; y < height; y++) {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++, input += 4, output += 3) {
                bgr[output] = bgra[input];
                bgr[output + 1] = bgra[input + 1];
                bgr[output + 2] = bgra[input + 2];
            }
        }
        return FaceImage.TakeBgr8(width, height, bgr);
    }

    // для вывода в полном размере модель получает тот же BGR Area, что и точный предпросмотр
    internal static FaceImage CopyExportImage(VideoEditorFrame frame, CancellationToken token) {
        PixelSize size = VideoPreviewDimensions.Fit(frame.Size);
        if (size == frame.Size) {
            return CopyVideoImage(frame, token);
        }
        token.ThrowIfCancellationRequested();
        using Mat bgra = frame.BorrowBgra();
        using Mat bgr = new();
        using Mat reduced = new();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        Cv2.Resize(bgr, reduced, new OpenCvSharp.Size(size.Width, size.Height), interpolation: InterpolationFlags.Area);
        token.ThrowIfCancellationRequested();
        byte[] pixels = new byte[FaceImage.GetBgr8Length(size.Width, size.Height)];
        Marshal.Copy(reduced.Data, pixels, 0, pixels.Length);
        return FaceImage.TakeBgr8(size.Width, size.Height, pixels);
    }

    // считаем косинус с реальными нормами обоих сохраненных массивов
    private static double Cosine(ReadOnlySpan<float> first, IReadOnlyList<float> second) {
        double dot = 0;
        double firstSquared = 0;
        double secondSquared = 0;
        for (int index = 0; index < first.Length; index++) {
            double left = first[index];
            double right = second[index];
            dot += left * right;
            firstSquared += left * left;
            secondSquared += right * right;
        }
        return Math.Clamp(dot / (Math.Sqrt(firstSquared) * Math.Sqrt(secondSquared)), -1, 1);
    }

    // освобождаем модели после последнего кадра покидаемого посещения
    public void Dispose() => pipeline.Dispose();
}
