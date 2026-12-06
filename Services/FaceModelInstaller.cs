using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal sealed record FaceModelArtifact(string Name, string FileName, int ByteLength, string Sha256, Uri DownloadUri);
internal readonly record struct FaceModelDownloadProgress(string Model, int DownloadedBytes, int TotalBytes);

internal sealed class FaceModelInstaller(HttpClient client) {
    public static FaceModelArtifact YuNet { get; } = new("YuNet", FaceWorkspacePaths.YuNetFileName, 232589,
        "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4",
        new("https://media.githubusercontent.com/media/opencv/opencv_zoo/f12e12798e8314f7c074a6656816c048dcc95b7a/" +
            "models/face_detection_yunet/face_detection_yunet_2023mar.onnx"));
    public static FaceModelArtifact SFace { get; } = new("SFace", FaceWorkspacePaths.SFaceFileName, 38696353,
        "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79",
        new("https://media.githubusercontent.com/media/opencv/opencv_zoo/ba91a3b91d00d76e86540d4013f944bd6b514e39/" +
            "models/face_recognition_sface/face_recognition_sface_2021dec.onnx"));

    private static readonly FaceModelArtifact[] Models = [YuNet, SFace];

    // при повторе сохраняем подходящие модели и заменяем только недостающие или поврежденные
    public async Task InstallAsync(FaceWorkspacePaths paths, IProgress<FaceModelDownloadProgress>? progress,
        CancellationToken token) {
        foreach (FaceModelArtifact model in Models) {
            token.ThrowIfCancellationRequested();
            if (paths.FindModelPath(model.FileName, recheck: true) is not null) {
                continue;
            }

            string target = Path.Combine(paths.UserModelsDirectory, model.FileName);
            VerifiedModelFile file = new(model.Name, model.ByteLength, model.Sha256);
            await VerifiedModelDownload.InstallAsync(client, model.DownloadUri, target, file,
                bytes => progress?.Report(new FaceModelDownloadProgress(file.Name, bytes, file.ByteLength)), token)
                .ConfigureAwait(false);
        }
    }

    // проверяем те же места и файлы, которые использует экран распознавания
    public static void Check(FaceWorkspacePaths paths, CancellationToken token) {
        List<string> invalid = [];
        foreach (FaceModelArtifact model in Models) {
            token.ThrowIfCancellationRequested();
            if (paths.FindModelPath(model.FileName, recheck: true) is null) {
                invalid.Add(model.Name);
            }
        }
        token.ThrowIfCancellationRequested();

        if (invalid.Count > 0) {
            throw new InvalidDataException($"Файлы отсутствуют или повреждены: {string.Join(", ", invalid)}.");
        }
    }
}
