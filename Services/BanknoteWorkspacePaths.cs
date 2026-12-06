using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;

namespace ImageVisionApp.Services;

internal sealed record BanknoteDinoPaths(string RuntimeDirectory, string ScriptPath) {
    public string PythonPath => OperatingSystem.IsWindows()
        ? Path.Combine(RuntimeDirectory, ".venv", "Scripts", "python.exe")
        : Path.Combine(RuntimeDirectory, ".venv", "bin", "python");
    public string WeightsDirectory => Path.Combine(RuntimeDirectory, "weights");

    public bool HasEnvironment => File.Exists(PythonPath);
    public bool HasWeights => File.Exists(Path.Combine(WeightsDirectory, "model.safetensors"));
    public bool HasLocalFiles => HasEnvironment && HasWeights && File.Exists(ScriptPath);
}

internal sealed record BanknoteWorkspacePaths(string ResourceRoot, string UserModelsDirectory) {
    public string ModelsDirectory => Path.Combine(ResourceRoot, "banknote-models");
    public BanknoteDinoPaths UserDinoPaths => new(Path.Combine(UserModelsDirectory, "grounding-dino"), DinoScript);
    private string DinoScript => Path.Combine(ResourceRoot, "integration", "banknote-detector", "detect.py");
    private string? SourceRoot { get; init; }

    public string? ModelsSetupGuidePath => FindGuide("README.md");
    public string? DinoSetupGuidePath => FindGuide("grounding-dino/README.md");

    private string? FindGuide(string relativePath) {
        string path = Path.Combine(ModelsDirectory, relativePath);
        return File.Exists(path) ? path : null;
    }

    private readonly record struct CheckpointFile(long Length, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc,
        string PhysicalPath, string ExpectedSha256);
    private static readonly ConcurrentDictionary<string, (CheckpointFile File, bool IsValid)> VerifiedFiles = new();

    // предпочитаем исправный встроенный файл, а замену скачиваем в папку пользователя
    public string? FindCheckpointDirectory(BanknoteCheckpointInfo checkpoint, bool verify = false) {
        if (HasCheckpointFile(ModelsDirectory, checkpoint, verify)) {
            return ModelsDirectory;
        }
        return HasCheckpointFile(UserModelsDirectory, checkpoint, verify) ? UserModelsDirectory : null;
    }

    // подготовка выпуска проверяет SHA даже без URL, экран сохраняет прежнее поведение
    private static bool HasCheckpointFile(string directory, BanknoteCheckpointInfo checkpoint, bool verify) {
        string path = Path.Combine(directory, checkpoint.RelativePath);
        if (!verify && checkpoint.DownloadUri is null) {
            return File.Exists(path);
        }

        try {
            FileInfo info = new(path);
            if (info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target) {
                info = target;
            }
            if (!info.Exists || info.Length != checkpoint.ByteLength) {
                VerifiedFiles.TryRemove(path, out _);
                return false;
            }

            var file = new CheckpointFile(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc,
                info.FullName, checkpoint.Sha256);
            if (!verify && VerifiedFiles.TryGetValue(path, out var verified) && verified.File == file) {
                return verified.IsValid;
            }

            using FileStream stream = File.OpenRead(info.FullName);
            bool isValid = stream.Length == checkpoint.ByteLength &&
                Convert.ToHexStringLower(SHA256.HashData(stream)) == checkpoint.Sha256;
            VerifiedFiles[path] = (file, isValid);
            return isValid;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            VerifiedFiles.TryRemove(path, out _);
            return false;
        }
    }

    // окружение можно установить рядом с проектом или в папку пользователя, скрипт идет со сборкой
    public BanknoteDinoPaths? FindDino() {
        BanknoteDinoPaths local = UserDinoPaths;
        if (local.HasLocalFiles) {
            return local;
        }
        var project = new BanknoteDinoPaths(Path.Combine(ModelsDirectory, "grounding-dino"), DinoScript);
        if (project.HasLocalFiles) {
            return project;
        }
        if (SourceRoot is not { } root) {
            return null;
        }
        var source = new BanknoteDinoPaths(Path.Combine(root, "banknote-models", "grounding-dino"), DinoScript);
        return source.HasLocalFiles ? source : null;
    }

    public static BanknoteWorkspacePaths Resolve() {
        string userData = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolderOption.DoNotVerify), "Library", "Application Support")
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return Resolve(AppContext.BaseDirectory, Environment.GetEnvironmentVariable(FaceWorkspacePaths.RootVariable),
            Path.Combine(userData, "ImageVisionApp", "banknote-models"));
    }

    // внутри .app используем ее ресурсы, в исходниках ищем корень проекта
    internal static BanknoteWorkspacePaths Resolve(string executableDirectory, string? configuredRoot,
        string userModelsDirectory) {
        DirectoryInfo start = new(executableDirectory);
        if (start.Name == "MacOS" && start.Parent is { Name: "Contents", Parent: { } bundle } contents &&
            bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) {
            return new BanknoteWorkspacePaths(Path.Combine(contents.FullName, "Resources"), userModelsDirectory) {
                SourceRoot = FindSourceRoot(bundle.Parent)
            };
        }

        if (configuredRoot is not null) {
            if (!Path.IsPathFullyQualified(configuredRoot) || !IsSourceRoot(configuredRoot)) {
                throw new InvalidOperationException(
                    $"{FaceWorkspacePaths.RootVariable} должен указывать на папку ImageVisionApp с проектом или каталогом моделей.");
            }
            return new BanknoteWorkspacePaths(Path.GetFullPath(configuredRoot), userModelsDirectory);
        }

        if (FindSourceRoot(start) is { } sourceRoot) {
            return new BanknoteWorkspacePaths(sourceRoot, userModelsDirectory);
        }
        throw new InvalidOperationException("Не найдены ресурсы приложения или папка исходников ImageVisionApp.");
    }

    private static string? FindSourceRoot(DirectoryInfo? start) {
        for (DirectoryInfo? directory = start; directory is not null; directory = directory.Parent) {
            if (IsSourceRoot(directory.FullName)) {
                return directory.FullName;
            }
        }
        return null;
    }

    private static bool IsSourceRoot(string directory) =>
        File.Exists(Path.Combine(directory, "ImageVisionApp.csproj")) ||
        File.Exists(Path.Combine(directory, "banknote-models", "catalog.json"));
}
