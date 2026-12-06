using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImageVisionApp.Models;
using Microsoft.Win32.SafeHandles;

namespace ImageVisionApp.Services;

internal sealed class FaceProfileStore {
    private const int LegacySchemaVersion = 1;
    private const int NumberedSchemaVersion = 2;
    private const int SchemaVersion = 3;
    private const int EmbeddingLength = 128;
    private const double NormTolerance = 1e-6;
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;

    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string root;
    private readonly bool useCheckout;
    private readonly string directory;
    private readonly string databasePath;
    private readonly string lockPath;

    // для существующей базы по-прежнему нужен подтвержденный корень рабочей копии
    public FaceProfileStore(string checkoutRoot) : this(ValidateCheckoutRoot(checkoutRoot), useCheckout: true) {
    }

    private FaceProfileStore(string root, bool useCheckout) {
        this.root = root;
        this.useCheckout = useCheckout;
        directory = Path.Combine(root, "face-data");
        databasePath = Path.Combine(directory, "profiles.json");
        lockPath = Path.Combine(directory, "profiles.lock");
    }

    // для запуска из архива создаем базу только внутри пользовательской папки приложения
    internal static FaceProfileStore ForApplicationDirectory(string applicationDirectory) {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        if (!Path.IsPathFullyQualified(applicationDirectory)) {
            throw new ArgumentException("Путь к пользовательской папке ImageVisionApp должен быть абсолютным.",
                nameof(applicationDirectory));
        }
        return new FaceProfileStore(Path.GetFullPath(applicationDirectory), useCheckout: false);
    }

    // принимаем только абсолютный существующий checkout с прежними маркерами
    private static string ValidateCheckoutRoot(string checkoutRoot) {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkoutRoot);
        if (!Path.IsPathFullyQualified(checkoutRoot)) {
            throw new ArgumentException("Путь к рабочей копии ImageVisionApp должен быть абсолютным.", nameof(checkoutRoot));
        }
        string fullPath = Path.GetFullPath(checkoutRoot);
        if (!IsCheckoutRoot(fullPath)) {
            throw new ArgumentException("В рабочей копии ImageVisionApp должны быть ImageVisionApp.csproj и .git.", nameof(checkoutRoot));
        }
        return fullPath;
    }

    // читаем и проверяем один снимок файла, на пустом старте папку не создаем
    public IReadOnlyList<FaceProfile> Load() {
        CheckStoragePaths();
        return Array.AsReadOnly(ReadDocument().Profiles.Select(ToSnapshot).ToArray());
    }

    // создаем профиль с новым ID и назначаем номера всей проверенной пачке
    public FaceProfile Create(string name, IEnumerable<FaceSampleInput> samples) {
        string normalizedName = NormalizeName(name);
        List<SampleRecord> values = CopySamples(samples);
        return Change(profiles => {
            long next = NumberSamples(values, 1);
            var profile = new ProfileRecord(Guid.NewGuid(), normalizedName, next, values, null);
            profiles.Add(profile);
            return profile;
        });
    }

    // меняем только имя записи, найденной по ID
    public FaceProfile Rename(Guid id, string name) {
        string normalizedName = NormalizeName(name);
        return Change(profiles => {
            int index = FindIndex(profiles, id);
            ProfileRecord renamed = profiles[index] with { Name = normalizedName };
            profiles[index] = renamed;
            return renamed;
        });
    }

    // берем следующий номер из актуальной записи под общей блокировкой
    public FaceProfile AddSamples(Guid id, IEnumerable<FaceSampleInput> samples) {
        List<SampleRecord> additions = CopySamples(samples);
        return Change(profiles => {
            int index = FindIndex(profiles, id);
            ProfileRecord current = profiles[index];
            long next = NumberSamples(additions, current.NextSampleNumber);
            ProfileRecord updated = current with { NextSampleNumber = next, Samples = [.. current.Samples, .. additions] };
            profiles[index] = updated;
            return updated;
        });
    }

    // меняем имя по постоянному ключу, сохраняя номер и весь вектор
    public FaceProfile RenameSample(Guid id, long number, string? name) {
        string? normalized = NormalizeSampleName(name);
        return Change(profiles => {
            ProfileRecord profile = profiles[FindIndex(profiles, id)];
            int index = FindSampleIndex(profile, number);
            profile.Samples[index] = profile.Samples[index] with { Name = normalized };
            return profile;
        });
    }

    // сохраняем рисунок до удаления первого вектора в той же записи
    public FaceProfile DeleteSample(Guid id, long number, string? testAvatarKeyPath = null) => Change(profiles => {
        int profileIndex = FindIndex(profiles, id);
        ProfileRecord profile = profiles[profileIndex];
        int index = FindSampleIndex(profile, number);
        if (profile.Samples.Count == 1) {
            throw new InvalidOperationException("Последний образец можно удалить вместе с профилем.");
        }
        if (index == 0 && profile.Avatar is null) {
            FaceProfileAvatarPattern pattern = FaceProfileAvatars.Freeze(id,
                Array.AsReadOnly(profile.Samples[0].Values), testAvatarKeyPath);
            profile = profile with { Avatar = new AvatarRecord(pattern.Bits, pattern.PaletteIndex) };
            profiles[profileIndex] = profile;
        }
        profile.Samples.RemoveAt(index);
        return profile;
    });

    // удаляем запись по ID и возвращаем ее снимок после успешной замены файла
    public FaceProfile Delete(Guid id) => Change(profiles => {
        int index = FindIndex(profiles, id);
        ProfileRecord removed = profiles[index];
        profiles.RemoveAt(index);
        return removed;
    });

    // перечитываем базу под блокировкой и подтверждаем изменение только после переноса файла
    private FaceProfile Change(Func<List<ProfileRecord>, ProfileRecord> change) {
        CheckStoragePaths();
        Directory.CreateDirectory(directory);
        using FileStream writeLock = AcquireWriteLock();

        ProfileDocument current = ReadDocument();
        ProfileRecord updated = change(current.Profiles);
        ValidateDocument(current);
        FaceProfile result = ToSnapshot(updated);
        WriteDocument(current);
        return result;
    }

    // проверяем выбранный корень и прямые пути перед чтением или созданием папки
    private void CheckStoragePaths() {
        if (useCheckout) {
            if (!IsCheckoutRoot(root)) {
                throw new IOException("Рабочая копия ImageVisionApp недоступна или в ней нет маркеров проекта.");
            }
        }
        else {
            CheckStorageEntry(new DirectoryInfo(root), isDirectory: true);
        }
        CheckStorageEntry(new DirectoryInfo(directory), isDirectory: true);
        CheckStorageEntry(new FileInfo(databasePath), isDirectory: false);
        CheckStorageEntry(new FileInfo(lockPath), isDirectory: false);
    }

    // принимаем и обычный .git, и файл-ссылку Git на отдельный каталог метаданных
    internal static bool IsCheckoutRoot(string root) {
        string git = Path.Combine(root, ".git");
        return File.Exists(Path.Combine(root, "ImageVisionApp.csproj")) &&
            (Directory.Exists(git) || File.Exists(git));
    }

    // отличаем отсутствующий путь от неверного типа или ссылки, в том числе оборванной
    private static void CheckStorageEntry(FileSystemInfo entry, bool isDirectory) {
        try {
            FileAttributes attributes = File.GetAttributes(entry.FullName);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget is not null) {
                throw new IOException($"Символическая ссылка недопустима в базе лиц: {entry.Name}.");
            }
            if (((attributes & FileAttributes.Directory) != 0) != isDirectory) {
                throw new IOException($"Неверный тип пути базы лиц: {entry.Name}.");
            }
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (entry.LinkTarget is not null) {
                throw new IOException($"Символическая ссылка недопустима в базе лиц: {entry.Name}.", error);
            }
        }
    }

    // удерживаем открытый дескриптор общей блокировки до конца транзакции
    private FileStream AcquireWriteLock() {
        FileStream? writeLock = null;
        try {
            writeLock = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            // на macOS FileShare.None сам по себе может пропустить отказ системной блокировки
            if (OperatingSystem.IsMacOS() && Flock(writeLock.SafeFileHandle, LockExclusive | LockNonBlocking) != 0) {
                throw new IOException($"macOS отклонила файловую блокировку, код {Marshal.GetLastPInvokeError()}.");
            }
            return writeLock;
        }
        catch (Exception error) {
            writeLock?.Dispose();
            if (error is IOException or UnauthorizedAccessException) {
                throw new IOException("Не удалось получить блокировку базы лиц. Если база занята, повторите попытку.", error);
            }
            throw;
        }
    }

    // читаем прежний или новый файл целиком и отличаем отсутствие файла от ошибки чтения
    private ProfileDocument ReadDocument() {
        FileStream stream;
        try {
            stream = File.Open(databasePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException) {
            return new ProfileDocument(SchemaVersion, FacePipelineService.PipelineVersion, []);
        }
        catch (DirectoryNotFoundException) when (!File.Exists(directory)) {
            return new ProfileDocument(SchemaVersion, FacePipelineService.PipelineVersion, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            throw new IOException("Не удалось открыть базу профилей лиц для чтения.", error);
        }

        using (stream) {
            ProfileDocument document;
            try {
                using JsonDocument json = JsonDocument.Parse(stream);
                JsonElement root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out JsonElement version) ||
                    version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number)) {
                    throw new InvalidDataException("В базе лиц не указана корректная версия схемы.");
                }
                document = number switch {
                    LegacySchemaVersion => ReadLegacy(root),
                    NumberedSchemaVersion => ReadNumberedDocument(root) with { Version = SchemaVersion },
                    SchemaVersion => ReadNumberedDocument(root),
                    _ => throw new InvalidDataException($"Неподдерживаемая версия схемы базы лиц: {number}.")
                };
            }
            catch (JsonException error) {
                throw new InvalidDataException("Поврежден JSON базы профилей лиц.", error);
            }
            ValidateDocument(document);
            return document;
        }
    }

    // читаем нумерованные образцы с необязательным источником фото
    private static ProfileDocument ReadNumberedDocument(JsonElement root) =>
        root.Deserialize<ProfileDocument>(JsonOptions) ??
        throw new InvalidDataException("В файле базы профилей отсутствуют данные.");

    // назначаем старым векторам номера только в памяти, без записи во время чтения
    private static ProfileDocument ReadLegacy(JsonElement root) {
        LegacyDocument? legacy = root.Deserialize<LegacyDocument>(JsonOptions);
        if (legacy?.Profiles is null) {
            throw new InvalidDataException("В базе лиц отсутствует список профилей.");
        }
        var profiles = new List<ProfileRecord>(legacy.Profiles.Count);
        foreach (LegacyProfile profile in legacy.Profiles) {
            if (profile?.Samples is null) {
                throw new InvalidDataException("В базе лиц есть профиль без образцов.");
            }
            List<SampleRecord> samples = profile.Samples.Select((values, index) =>
                new SampleRecord(index + 1L, values, null)).ToList();
            profiles.Add(new ProfileRecord(profile.Id, profile.Name, samples.Count + 1L, samples, null));
        }
        return new ProfileDocument(SchemaVersion, legacy.PipelineVersion, profiles);
    }

    // сбрасываем готовый JSON на диск, закрываем его и переносим в пределах одной папки
    private void WriteDocument(ProfileDocument document) {
        string temporaryPath = Path.Combine(directory, $"profiles.{Guid.NewGuid():N}.tmp");
        bool ownsTemporaryFile = false;
        try {
            FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using (FileStream stream = new(temporaryPath, options)) {
                ownsTemporaryFile = true;
                JsonSerializer.Serialize(stream, document, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, databasePath, overwrite: true);
            ownsTemporaryFile = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            throw new IOException("Не удалось сохранить базу профилей лиц. Изменение не подтверждено.", error);
        }
        finally {
            if (ownsTemporaryFile) {
                try {
                    File.Delete(temporaryPath);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                    // сохраняем исходную ошибку записи, если папка больше не разрешает удаление
                }
            }
        }
    }

    // отклоняем несовместимую или неполную базу до выдачи снимка и до записи
    private static void ValidateDocument(ProfileDocument document) {
        if (document.Version != SchemaVersion) {
            throw new InvalidDataException($"Неподдерживаемая версия схемы базы лиц: {document.Version}.");
        }
        if (document.PipelineVersion != FacePipelineService.PipelineVersion) {
            throw new InvalidDataException("Версия конвейера базы лиц несовместима с текущими моделями.");
        }
        if (document.Profiles is null) {
            throw new InvalidDataException("В базе лиц отсутствует список профилей.");
        }

        HashSet<Guid> ids = new();
        foreach (ProfileRecord profile in document.Profiles) {
            if (profile is null || profile.Id == Guid.Empty || !ids.Add(profile.Id)) {
                throw new InvalidDataException("В базе лиц есть пустой или повторяющийся ID профиля.");
            }
            if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name != profile.Name.Trim()) {
                throw new InvalidDataException($"У профиля {profile.Id} отсутствует корректное имя.");
            }
            if (profile.Samples is null || profile.Samples.Count == 0) {
                throw new InvalidDataException($"У профиля {profile.Id} отсутствуют образцы.");
            }
            long previous = 0;
            foreach (SampleRecord sample in profile.Samples) {
                if (sample is null || sample.Number <= previous || sample.Values is null || !IsValidVector(sample.Values) ||
                    sample.Name != NormalizeSampleName(sample.Name)) {
                    throw new InvalidDataException($"У профиля {profile.Id} есть неверный номер, имя или вектор образца.");
                }
                if (sample.SourcePhoto is { } source &&
                    (!FaceSamplePhoto.IsAbsoluteLocalPath(source.Path) || !source.ToPhoto().HasValidBounds())) {
                    throw new InvalidDataException($"У профиля {profile.Id} неверный путь или рамка исходного фото.");
                }
                previous = sample.Number;
            }
            if (profile.NextSampleNumber <= previous) {
                throw new InvalidDataException($"У профиля {profile.Id} неверный следующий номер образца.");
            }
            if (profile.Avatar is { } avatar && (avatar.Bits is 0 or > 0x0fffffffu || (uint)avatar.PaletteIndex > 7)) {
                throw new InvalidDataException($"У профиля {profile.Id} неверный узор аватара.");
            }
            if (profile.Samples[0].Number > 1 && profile.Avatar is null) {
                throw new InvalidDataException($"У профиля {profile.Id} отсутствует аватар удаленного первого образца.");
            }
        }
    }

    // копируем признаки и имя, вместе с ними проверяем метаданные локального фото
    private static List<SampleRecord> CopySamples(IEnumerable<FaceSampleInput> samples) {
        ArgumentNullException.ThrowIfNull(samples);
        var owned = new List<SampleRecord>();
        foreach (FaceSampleInput sample in samples) {
            if (sample?.Embedding is not { PipelineVersion: FacePipelineService.PipelineVersion } embedding) {
                throw new ArgumentException("Образец должен быть рассчитан текущей версией конвейера лиц.", nameof(samples));
            }
            float[] vector = embedding.Values.ToArray();
            if (!IsValidVector(vector)) {
                throw new ArgumentException("Образец должен содержать 128 конечных чисел с нормой 1.", nameof(samples));
            }
            if (sample.SourcePhoto is { } source && (!FaceSamplePhoto.CanOpenPath(source.Path) || !source.HasValidBounds())) {
                throw new ArgumentException("Для исходного фото нужен абсолютный локальный путь и корректная рамка.", nameof(samples));
            }
            owned.Add(new SampleRecord(0, vector, NormalizeSampleName(sample.Name),
                sample.SourcePhoto is { } photo ? SourcePhotoRecord.FromPhoto(photo) : null));
        }
        if (owned.Count == 0) {
            throw new ArgumentException("Профилю нужен хотя бы один образец.", nameof(samples));
        }
        return owned;
    }

    // не используем удаленные номера и отказываем при исчерпании счетчика
    private static long NumberSamples(List<SampleRecord> samples, long first) {
        if (first > long.MaxValue - samples.Count) {
            throw new InvalidOperationException("Номера образцов исчерпаны.");
        }
        for (int i = 0; i < samples.Count; i++) {
            samples[i] = samples[i] with { Number = first + i };
        }
        return first + samples.Count;
    }

    // пустое имя возвращает стандартную подпись с номером
    internal static string? NormalizeSampleName(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    // сверяем длину и норму, исходные значения вектора не исправляем
    private static bool IsValidVector(ReadOnlySpan<float> vector) {
        if (vector.Length != EmbeddingLength) {
            return false;
        }
        double squaredNorm = 0;
        foreach (float value in vector) {
            if (!float.IsFinite(value)) {
                return false;
            }
            squaredNorm += (double)value * value;
        }
        return Math.Abs(Math.Sqrt(squaredNorm) - 1) <= NormTolerance;
    }

    // убираем внешние пробелы при вводе имени и отклоняем пустой результат
    private static string NormalizeName(string name) {
        if (string.IsNullOrWhiteSpace(name)) {
            throw new ArgumentException("Имя профиля не должно быть пустым.", nameof(name));
        }
        return name.Trim();
    }

    // находим ровно одну запись по уникальному ID, совпадение имен не имеет значения
    private static int FindIndex(List<ProfileRecord> profiles, Guid id) {
        int index = profiles.FindIndex(profile => profile.Id == id);
        if (index < 0) {
            throw new KeyNotFoundException($"Профиль {id} не найден.");
        }
        return index;
    }

    // позиция внутри списка может меняться, ключ остается прежним
    private static int FindSampleIndex(ProfileRecord profile, long number) {
        int index = profile.Samples.FindIndex(sample => sample.Number == number);
        return index >= 0 ? index : throw new KeyNotFoundException($"Образец №{number} не найден.");
    }

    // передаем вызывающему проверенные значения без доступа к изменению записи
    private static FaceProfile ToSnapshot(ProfileRecord profile) => new(profile.Id, profile.Name,
        profile.Samples.Select(sample => new FaceProfileSample(sample.Number, sample.Name, sample.Values, sample.SourcePhoto?.ToPhoto())),
        profile.Avatar is { } avatar ? new FaceProfileAvatarPattern(avatar.Bits, avatar.PaletteIndex) : null);

    // проверяем эксклюзивную блокировку на том же дескрипторе macOS
    [DllImport("libSystem.B.dylib", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int operation);

    private sealed record ProfileDocument(int Version, string PipelineVersion, List<ProfileRecord> Profiles);
    private sealed record ProfileRecord(Guid Id, string Name, long NextSampleNumber, List<SampleRecord> Samples,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AvatarRecord? Avatar);
    private sealed record SampleRecord(long Number, float[] Values,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SourcePhotoRecord? SourcePhoto = null);
    private sealed record SourcePhotoRecord(string Path, int Width, int Height, [property: JsonRequired] BoundsRecord Bounds) {
        // переносим все четыре координаты в сохраняемую запись
        public static SourcePhotoRecord FromPhoto(FaceSamplePhoto photo) => new(photo.Path, photo.Width, photo.Height,
            new BoundsRecord(photo.Bounds.Left, photo.Bounds.Top, photo.Bounds.Right, photo.Bounds.Bottom));

        // возвращаем рамку для проверки и показа уже прочитанного образца
        public FaceSamplePhoto ToPhoto() => new(Path, Width, Height, new FaceBounds(Bounds.Left, Bounds.Top, Bounds.Right, Bounds.Bottom));
    }
    private readonly record struct BoundsRecord([property: JsonRequired] float Left, [property: JsonRequired] float Top,
        [property: JsonRequired] float Right, [property: JsonRequired] float Bottom);
    private sealed record AvatarRecord([property: JsonRequired] uint Bits, [property: JsonRequired] int PaletteIndex);
    private sealed record LegacyDocument(int Version, string PipelineVersion, List<LegacyProfile> Profiles);
    private sealed record LegacyProfile(Guid Id, string Name, List<float[]> Samples);
}
