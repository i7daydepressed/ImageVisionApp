using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ImageVisionApp.Services;

internal sealed record BanknoteClass(string Label, string CurrencyName, int Nominal);

internal sealed record BanknoteDesignGroup(string PairLabel, string First, string Second);

internal sealed record BanknoteModelInfo(string DisplayName, string Purpose, IReadOnlyList<BanknoteClass> Classes,
    IReadOnlyList<BanknoteDesignGroup>? DesignGroups = null);

internal sealed record BanknoteCheckpointInfo(
    string Id, BanknoteModelInfo Model, string DisplayName, string Stage, int Epoch, DateTimeOffset ExportedAt,
    string RelativePath, int ByteLength, string Sha256, string ValidationMetric, double ValidationValue, int? DesignEpoch = null,
    bool PreliminarySearchByDefault = false, Uri? DownloadUri = null, bool RotationEnsemble = false) {
    public string ModelName => BanknoteModelCatalog.Architecture;
}

internal static class BanknoteModelCatalog {
    public const string Architecture = "ResNet-18";
    private const string RussianRuble = "Российский рубль";
    private const string SovietRuble = "Советский рубль";
    private const string BelarusianRuble = "Белорусский рубль";
    internal const string CatalogFile = "catalog.json";
    private static readonly JsonSerializerOptions CatalogOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private sealed record CatalogDocument(int Version, CatalogEntry[] Checkpoints, string[]? ReleaseCheckpointIds = null);

    private sealed record CatalogEntry(
        string Id, string Profile, string DisplayName, string Stage, int Epoch, DateTimeOffset ExportedAt,
        string Path, int ByteLength, string Sha256, string ValidationMetric, double ValidationValue,
        int? DesignEpoch = null, bool PreliminarySearchByDefault = false, string? DownloadUrl = null,
        bool RotationEnsemble = false);

    // порядок совпадает с индексами выходов ONNX, первые две и десять меток составляют меньшие наборы
    private static readonly BanknoteClass[] Classes = [
        new("RUB_0050", RussianRuble, 50), new("RUB_0100", RussianRuble, 100),
        new("RUB_0200", RussianRuble, 200), new("RUB_0500", RussianRuble, 500),
        new("SUR_0050", SovietRuble, 50), new("SUR_0100", SovietRuble, 100),
        new("BYN_0050", BelarusianRuble, 50), new("BYN_0100", BelarusianRuble, 100),
        new("BYN_0200", BelarusianRuble, 200), new("BYN_0500", BelarusianRuble, 500),
        new("RUB_2000", RussianRuble, 2000)
    ];

    private static readonly BanknoteModelInfo PilotTwo = new(
        $"{Architecture} · 2 класса", "Пилот для российских банкнот 50 и 100 рублей.", Array.AsReadOnly(Classes[..2]));
    private static readonly BanknoteModelInfo PilotTen = new(
        $"{Architecture} · 10 классов", "Промежуточный пилот для 10 классов российских, советских и белорусских банкнот.",
        Array.AsReadOnly(Classes[..10]));
    private static readonly BanknoteModelInfo PilotEleven = new(
        $"{Architecture} · 11 классов", "Промежуточный пилот для 11 классов российских, советских и белорусских банкнот.",
        Array.AsReadOnly(Classes));

    // у моделей с дизайном общий порядок групп, в каждой по два последовательных логита
    private static readonly IReadOnlyList<BanknoteDesignGroup> DesignGroups = Array.AsReadOnly<BanknoteDesignGroup>([
        new("RUB_0100", "Образец 1997 года", "Выпуск 2022 года"),
        new("RUB_0500", "Модификация 2004 года", "Модификация 2010 года"),
        new("SUR_0003", "Образец 1961 года", "Образец 1991 года"),
        new("SUR_0005", "Образец 1961 года", "Образец 1991 года")
    ]);

    private static readonly BanknoteModelInfo PilotSixWithDesign = new(
        $"{Architecture} · 6 классов и дизайн", "Пилот для 6 классов и изученных версий дизайна четырёх из них.",
        Array.AsReadOnly<BanknoteClass>([.. Classes[..4], new("SUR_0003", SovietRuble, 3), new("SUR_0005", SovietRuble, 5)]),
        DesignGroups);

    // полный порядок меток задан независимо от порядка выходов предыдущих моделей
    private static readonly BanknoteModelInfo FullWithDesign = new(
        $"{Architecture} · 23 класса и дизайн", "Распознавание 23 пар валюты и номинала и изученных версий дизайна четырёх из них.",
        Array.AsReadOnly<BanknoteClass>([
            new("RUB_0005", RussianRuble, 5), new("RUB_0010", RussianRuble, 10),
            new("RUB_0050", RussianRuble, 50), new("RUB_0100", RussianRuble, 100),
            new("RUB_0200", RussianRuble, 200), new("RUB_0500", RussianRuble, 500),
            new("RUB_1000", RussianRuble, 1000), new("RUB_2000", RussianRuble, 2000), new("RUB_5000", RussianRuble, 5000),
            new("SUR_0001", SovietRuble, 1), new("SUR_0003", SovietRuble, 3), new("SUR_0005", SovietRuble, 5),
            new("SUR_0010", SovietRuble, 10), new("SUR_0025", SovietRuble, 25),
            new("SUR_0050", SovietRuble, 50), new("SUR_0100", SovietRuble, 100),
            new("BYN_0005", BelarusianRuble, 5), new("BYN_0010", BelarusianRuble, 10), new("BYN_0020", BelarusianRuble, 20),
            new("BYN_0050", BelarusianRuble, 50), new("BYN_0100", BelarusianRuble, 100),
            new("BYN_0200", BelarusianRuble, 200), new("BYN_0500", BelarusianRuble, 500)
        ]), DesignGroups);

    private static readonly BanknoteModelInfo FullWithDesignDino = FullWithDesign with {
        DisplayName = $"{Architecture} · 23 класса и дизайн · DINO +7%",
        Purpose = "Распознавание валюты, номинала и дизайна. Обучена на вырезках Grounding DINO с запасом 7%."
    };

    // показываем выпущенные чекпоинты первыми, локальные пилоты сохраняют порядок каталога
    public static IReadOnlyList<BanknoteCheckpointInfo> Read(string modelDirectory) {
        IReadOnlyList<BanknoteCheckpointInfo> checkpoints = Read(modelDirectory, out string[]? releaseIds);
        if (releaseIds is null) {
            return checkpoints;
        }
        IReadOnlyList<BanknoteCheckpointInfo> release = SelectRelease(checkpoints, releaseIds);
        return release.Concat(checkpoints.Where(checkpoint => !release.Contains(checkpoint))).ToArray();
    }

    public static IReadOnlyList<BanknoteCheckpointInfo> ReadRelease(string modelDirectory) =>
        ReadRelease(modelDirectory, checkpoint => File.Exists(Path.Combine(modelDirectory, checkpoint.RelativePath)));

    // старые каталоги могли предоставить загрузки или только уже размещенные локальные файлы
    internal static IReadOnlyList<BanknoteCheckpointInfo> ReadRelease(string modelDirectory,
        Func<BanknoteCheckpointInfo, bool> hasLocalFile) {
        IReadOnlyList<BanknoteCheckpointInfo> checkpoints = Read(modelDirectory, out string[]? releaseIds);
        if (releaseIds is null) {
            BanknoteCheckpointInfo[] downloadable = checkpoints.Where(checkpoint => checkpoint.DownloadUri is not null).ToArray();
            return downloadable.Length > 0 ? downloadable : checkpoints.Where(hasLocalFile).ToArray();
        }
        return SelectRelease(checkpoints, releaseIds);
    }

    private static IReadOnlyList<BanknoteCheckpointInfo> SelectRelease(
        IReadOnlyList<BanknoteCheckpointInfo> checkpoints, string[] releaseIds) {
        if (releaseIds.Length == 0) {
            throw new InvalidOperationException($"Список releaseCheckpointIds в {CatalogFile} пуст.");
        }

        var byId = checkpoints.ToDictionary(checkpoint => checkpoint.Id, StringComparer.OrdinalIgnoreCase);
        List<BanknoteCheckpointInfo> release = new(releaseIds.Length);
        foreach (string id in releaseIds) {
            if (string.IsNullOrWhiteSpace(id) || !byId.Remove(id, out BanknoteCheckpointInfo? checkpoint)) {
                throw new InvalidOperationException(
                    $"Чекпоинт выпуска «{id}» отсутствует в {CatalogFile} или повторяется в releaseCheckpointIds.");
            }
            release.Add(checkpoint);
        }
        return release;
    }

    // читаем снимок каталога, а порядок выходов ResNet выбираем по проверенному профилю
    private static IReadOnlyList<BanknoteCheckpointInfo> Read(string modelDirectory, out string[]? releaseIds) {
        CatalogDocument? catalog;
        try {
            using FileStream stream = File.OpenRead(Path.Combine(modelDirectory, CatalogFile));
            catalog = JsonSerializer.Deserialize<CatalogDocument>(stream, CatalogOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
            throw new InvalidOperationException($"Не удалось прочитать banknote-models/{CatalogFile}. {error.Message}", error);
        }

        if (catalog is not { Version: 1 }) {
            throw new InvalidOperationException($"Не поддерживается версия banknote-models/{CatalogFile}. Ожидается версия 1.");
        }

        releaseIds = catalog.ReleaseCheckpointIds;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkpoints = new List<BanknoteCheckpointInfo>(catalog.Checkpoints.Length);
        foreach (CatalogEntry entry in catalog.Checkpoints) {
            if (entry is null || !HasValidMetadata(entry)) {
                throw new InvalidOperationException($"Проверьте данные записи №{checkpoints.Count + 1} в {CatalogFile}.");
            }
            if (!IsRelativeOnnxPath(entry.Path)) {
                throw new InvalidOperationException($"У чекпоинта «{entry.Id}» нужен относительный путь к ONNX внутри banknote-models.");
            }
            if (!ids.Add(entry.Id) || !paths.Add(entry.Path)) {
                throw new InvalidOperationException($"У чекпоинта «{entry.Id}» повторяется идентификатор или путь к файлу.");
            }

            BanknoteModelInfo model = entry.Profile switch {
                "resnet18-2" => PilotTwo,
                "resnet18-10" => PilotTen,
                "resnet18-11" => PilotEleven,
                "resnet18-6-design" => PilotSixWithDesign,
                "resnet18-23-design" => FullWithDesign,
                "resnet18-23-design-dino7" => FullWithDesignDino,
                _ => throw new InvalidOperationException($"Профиль «{entry.Profile}» чекпоинта «{entry.Id}» не поддерживается.")
            };
            Uri? downloadUri = null;
            if (entry.DownloadUrl is not null &&
                (!Uri.TryCreate(entry.DownloadUrl, UriKind.Absolute, out downloadUri) ||
                downloadUri.Scheme != Uri.UriSchemeHttps || downloadUri.Host.Length == 0 ||
                downloadUri.UserInfo.Length != 0)) {
                throw new InvalidOperationException($"У чекпоинта «{entry.Id}» нужен действительный HTTPS-адрес загрузки.");
            }

            checkpoints.Add(new BanknoteCheckpointInfo(
                entry.Id, model, entry.DisplayName, entry.Stage, entry.Epoch, entry.ExportedAt, entry.Path,
                entry.ByteLength, entry.Sha256.ToLowerInvariant(), entry.ValidationMetric, entry.ValidationValue,
                entry.DesignEpoch, entry.PreliminarySearchByDefault, downloadUri,
                entry.RotationEnsemble && model == FullWithDesignDino));
        }

        return checkpoints;
    }

    private static bool HasValidMetadata(CatalogEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.Id) && !string.IsNullOrWhiteSpace(entry.DisplayName) &&
        !string.IsNullOrWhiteSpace(entry.Stage) && !string.IsNullOrWhiteSpace(entry.ValidationMetric) &&
        entry.Epoch > 0 && entry.DesignEpoch is not <= 0 && entry.ExportedAt != default &&
        entry.ByteLength > 0 && entry.Sha256.Length == 64 && entry.Sha256.All(Uri.IsHexDigit) &&
        entry.ValidationValue is >= 0 and <= 1;

    // сохраняем одинаковые относительные пути в каталоге на macOS и Windows
    private static bool IsRelativeOnnxPath(string path) =>
        path.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) &&
        path.IndexOfAny(['\\', ':', '\0']) < 0 &&
        path.Split('/').All(part => !string.IsNullOrWhiteSpace(part) && part is not ("." or ".."));
}
