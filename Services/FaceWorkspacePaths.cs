using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace ImageVisionApp.Services;

internal sealed class FaceWorkspacePaths {
    public const string RootVariable = "IMAGEVISIONAPP_CHECKOUT_ROOT";
    public const string YuNetFileName = "face_detection_yunet_2023mar.onnx";
    public const string SFaceFileName = "face_recognition_sface_2021dec.onnx";

    private readonly record struct ModelFile(long Length, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc);

    private static readonly ConcurrentDictionary<string, (ModelFile File, bool Valid)> VerifiedFiles = new();
    private readonly string applicationDirectory;
    private readonly string? additionalModelsDirectory;

    public string? CheckoutRoot { get; }
    public string ModelsDirectory { get; }
    public string UserModelsDirectory => Path.Combine(applicationDirectory, "face-models");

    private FaceWorkspacePaths(string modelsDirectory, string applicationDirectory, string? checkoutRoot,
        string? additionalModelsDirectory = null) {
        ModelsDirectory = modelsDirectory;
        this.applicationDirectory = applicationDirectory;
        CheckoutRoot = checkoutRoot;
        this.additionalModelsDirectory = additionalModelsDirectory;
    }

    public string? FaceSetupGuidePath {
        get {
            foreach (string directory in ModelDirectories()) {
                string guide = Path.Combine(directory, "README.md");
                if (File.Exists(guide)) {
                    return guide;
                }
            }
            return null;
        }
    }

    // определяем пути процесса приложения независимо от текущей рабочей папки
    public static FaceWorkspacePaths Resolve() =>
        Resolve(AppContext.BaseDirectory, Environment.GetEnvironmentVariable(RootVariable));

    // берем пользовательскую папку так же, как установщик моделей банкнот
    public static FaceWorkspacePaths Resolve(string baseDirectory, string? configuredRoot) {
        string userData = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolderOption.DoNotVerify), "Library", "Application Support")
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return Resolve(baseDirectory, configuredRoot, Path.Combine(userData, "ImageVisionApp"));
    }

    // явно указанный проект сохраняет приоритет, standalone использует ресурсы сборки и папку пользователя
    internal static FaceWorkspacePaths Resolve(string baseDirectory, string? configuredRoot, string applicationDirectory) {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        if (!Path.IsPathFullyQualified(applicationDirectory)) {
            throw new ArgumentException("Путь к пользовательской папке ImageVisionApp должен быть абсолютным.",
                nameof(applicationDirectory));
        }
        applicationDirectory = Path.GetFullPath(applicationDirectory);
        DirectoryInfo executable = new(baseDirectory);
        string? bundleModels = executable.Name == "MacOS" &&
            executable.Parent is { Name: "Contents", Parent: { } bundle } contents &&
            bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(contents.FullName, "Resources", "face-models")
                : null;

        if (configuredRoot is not null) {
            if (!Path.IsPathFullyQualified(configuredRoot) || !IsSourceRoot(configuredRoot)) {
                throw new InvalidOperationException(
                    $"{RootVariable} должен содержать абсолютный путь к папке ImageVisionApp с ImageVisionApp.csproj.");
            }
            string root = Path.GetFullPath(configuredRoot);
            return new FaceWorkspacePaths(Path.Combine(root, "face-models"), applicationDirectory,
                FaceProfileStore.IsCheckoutRoot(root) ? root : null, bundleModels);
        }

        string? sourceRoot = null;
        for (DirectoryInfo? parent = executable; parent is not null; parent = parent.Parent) {
            if (IsSourceRoot(parent.FullName)) {
                sourceRoot = parent.FullName;
                break;
            }
        }

        string? checkoutRoot = sourceRoot is not null && FaceProfileStore.IsCheckoutRoot(sourceRoot) ? sourceRoot : null;
        string projectModels = Path.Combine(sourceRoot ?? executable.FullName, "face-models");
        return new FaceWorkspacePaths(bundleModels ?? projectModels, applicationDirectory,
            checkoutRoot, bundleModels is not null && sourceRoot is not null ? projectModels : null);
    }

    // оставляем прежнюю базу клона, а из архива или установленной .app пишем только в папку пользователя
    public FaceProfileStore CreateProfileStore() => CheckoutRoot is { } root
        ? new FaceProfileStore(root)
        : FaceProfileStore.ForApplicationDirectory(applicationDirectory);

    // при открытии настроек проверяем наличие файлов без чтения их содержимого
    public bool HasModelFile(string fileName) {
        FaceModelArtifact model = GetModel(fileName);
        foreach (string directory in ModelDirectories()) {
            if (File.Exists(Path.Combine(directory, model.FileName))) {
                return true;
            }
        }
        return false;
    }

    // подбираем каждый ONNX отдельно, поврежденный файл не заслоняет проверенную копию в другой папке
    public string? FindModelPath(string fileName, bool recheck = false) {
        FaceModelArtifact model = GetModel(fileName);
        foreach (string directory in ModelDirectories()) {
            string path = Path.Combine(directory, model.FileName);
            if (IsVerifiedFile(path, model, recheck)) {
                return path;
            }
        }
        return null;
    }

    // по умолчанию импорт получает полный конвейер, детекция требует только YuNet
    public FacePipelineService CreatePipeline(FaceRecognitionMode mode = FaceRecognitionMode.WithProfiles) {
        try {
            return new FacePipelineService(RequireModelPath(YuNetFileName),
                mode == FaceRecognitionMode.DetectOnly ? null : RequireModelPath(SFaceFileName));
        }
        catch (Exception error) {
            throw new InvalidOperationException(
                $"Модели лиц недоступны. Откройте настройку установки моделей лиц.{Environment.NewLine}{error.Message}", error);
        }
    }

    // выводим имя нужного файла и фактически проверенные папки
    private string RequireModelPath(string fileName) => FindModelPath(fileName) ??
        throw new FileNotFoundException($"Файл {fileName} отсутствует или не прошел проверку. Папки: {string.Join(", ", ModelDirectories())}.");

    // сверяем имя по известным моделям до доступа к файловой системе
    private static FaceModelArtifact GetModel(string fileName) => fileName switch {
        YuNetFileName => FaceModelInstaller.YuNet,
        SFaceFileName => FaceModelInstaller.SFace,
        _ => throw new ArgumentException("Неизвестное имя модели лиц.", nameof(fileName))
    };

    // источник может предоставить только часть моделей, пользовательский каталог всегда доступен для поиска
    private IEnumerable<string> ModelDirectories() {
        yield return ModelsDirectory;
        if (additionalModelsDirectory is not null && additionalModelsDirectory != ModelsDirectory) {
            yield return additionalModelsDirectory;
        }
        if (UserModelsDirectory != ModelsDirectory && UserModelsDirectory != additionalModelsDirectory) {
            yield return UserModelsDirectory;
        }
    }

    // настройки могут запросить новый SHA, движок отдельно проверит точные байты, которые передаст OpenCV
    private static bool IsVerifiedFile(string path, FaceModelArtifact model, bool recheck) {
        string verifiedPath = path;
        try {
            FileInfo info = new(path);
            // длина ссылки отличается от длины модели, поэтому проверяем сам файл
            if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target) {
                info = target;
                verifiedPath = target.FullName;
            }
            if (!info.Exists || info.Length != model.ByteLength) {
                VerifiedFiles.TryRemove(verifiedPath, out _);
                return false;
            }
            var file = new ModelFile(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
            if (!recheck && VerifiedFiles.TryGetValue(verifiedPath, out var verified) && verified.File == file) {
                return verified.Valid;
            }

            using FileStream input = File.OpenRead(verifiedPath);
            bool valid = Convert.ToHexStringLower(SHA256.HashData(input)).Equals(model.Sha256, StringComparison.OrdinalIgnoreCase);
            VerifiedFiles[verifiedPath] = (file, valid);
            return valid;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            VerifiedFiles.TryRemove(verifiedPath, out _);
            return false;
        }
    }

    // исходники содержат проект и в клоне, и в ZIP
    private static bool IsSourceRoot(string path) => File.Exists(Path.Combine(path, "ImageVisionApp.csproj"));
}
