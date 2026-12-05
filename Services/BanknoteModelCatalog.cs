using System;
using System.Collections.Generic;
using System.Linq;

namespace ImageVisionApp.Services;

internal enum BanknoteCheckpoint { Head, Finetuned, Balanced, WithoutPhonePhotos, WithPhonePhotos }

internal sealed record BanknoteClass(string Label, string CurrencyName, int Nominal);

internal sealed record BanknoteModelInfo(string DisplayName, string Purpose, IReadOnlyList<BanknoteClass> Classes);

internal sealed record BanknoteCheckpointInfo(
    BanknoteCheckpoint Id, BanknoteModelInfo Model, string DisplayName, string Stage, int Epoch, DateTimeOffset ExportedAt,
    string FileName, int ByteLength, string Sha256, string ValidationMetric, double ValidationValue) {
    public string ModelName => BanknoteModelCatalog.Architecture;
}

internal static class BanknoteModelCatalog {
    public const string Architecture = "ResNet-18";
    private const string RussianRuble = "Российский рубль";
    private const string SovietRuble = "Советский рубль";
    private const string BelarusianRuble = "Белорусский рубль";
    private const string BalancedAccuracy = "Сбалансированная точность на валидационной выборке пилота";
    private const string MacroGroupRecall = "Макроусреднённая полнота по группам на валидационной выборке пилота";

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

    public static IReadOnlyList<BanknoteCheckpointInfo> Checkpoints { get; } = Array.AsReadOnly<BanknoteCheckpointInfo>([
        new(BanknoteCheckpoint.Head, PilotTwo, "Head", "head", 15,
            new DateTimeOffset(2026, 12, 5, 20, 21, 51, TimeSpan.FromHours(4)),
            "2026-12-05_20-21_head_epoch-15.onnx", 44_700_750,
            "1ecdf0d23e40635b2b375c0e91cf49872ab5ba7f274f46192e99a448615ffbab", BalancedAccuracy, 0.9375),
        new(BanknoteCheckpoint.Finetuned, PilotTwo, "Finetuned", "finetuned", 7,
            new DateTimeOffset(2026, 12, 5, 20, 21, 52, TimeSpan.FromHours(4)),
            "2026-12-05_20-21_finetuned_epoch-7.onnx", 44_700_755,
            "fe2afc2faf8b724cfb3ede14fca1575246ed3ec3987ea7ac868f410fe14343a9", BalancedAccuracy, 1.0),
        new(BanknoteCheckpoint.Balanced, PilotTen, "Balanced", "balanced/all", 7,
            new DateTimeOffset(2026, 12, 6, 0, 16, 2, TimeSpan.FromHours(4)),
            "2026-12-06_00-16_balanced_epoch-7.onnx", 44_717_482,
            "60af921df2eb3c611b9fd8951471df6cc354a6a20bae6e441f7a2c11839aa46f", MacroGroupRecall, 0.9916666667),
        new(BanknoteCheckpoint.WithoutPhonePhotos, PilotEleven, "Без тел. фото", "all", 8,
            new DateTimeOffset(2026, 12, 6, 0, 16, 3, TimeSpan.FromHours(4)),
            "2026-12-06_00-16_without-phone_epoch-8.onnx", 44_719_552,
            "e446f05ea7a6c7c92762532947626115e0bcdc4e041c7709d054dd6774e1be12", MacroGroupRecall, 1.0),
        new(BanknoteCheckpoint.WithPhonePhotos, PilotEleven, "С тел. фото", "all", 8,
            new DateTimeOffset(2026, 12, 6, 0, 16, 3, TimeSpan.FromHours(4)),
            "2026-12-06_00-16_with-phone_epoch-8.onnx", 44_719_549,
            "211aab04ed7d09d305a615885fcdb7a4eb949170f06a16c5e1fdcc1360fb10a8", MacroGroupRecall, 1.0)
    ]);

    // сверяем идентификатор с каталогом перед обращением к файлу весов
    public static BanknoteCheckpointInfo GetCheckpoint(BanknoteCheckpoint checkpoint) =>
        Checkpoints.FirstOrDefault(candidate => candidate.Id == checkpoint)
        ?? throw new ArgumentOutOfRangeException(nameof(checkpoint));
}
