using System;
using System.Collections.Generic;
using Avalonia.Media;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal enum FaceFrameColorMode { Common, KnownAndUnknown }

internal sealed class FaceRecognitionAppearance {
    private readonly Dictionary<Guid, Color> highlightColors = new();

    public bool RecognitionEnabled { get; set; } = true;
    public bool RecognitionWithProfiles { get; set; } = true;
    public bool HighlightEnabled { get; set; }
    public bool HighlightUsesProfileColors { get; set; }
    public Color HighlightColor { get; set; } = Colors.Turquoise;
    public IReadOnlyDictionary<Guid, Color> HighlightedProfiles => highlightColors;
    public bool ShowProfileNames { get; set; } = true;
    public bool ShowUnknownLabels { get; set; }
    public FaceFrameColorMode ColorMode { get; set; }
    public Color CommonColor { get; set; } = Colors.Gold;
    public Color KnownColor { get; set; } = Colors.Gold;
    public Color UnknownColor { get; set; } = Colors.Turquoise;

    // один профиль участвует в подсветке один раз и сохраняет свой цвет между кадрами
    public bool AddHighlight(Guid id, Color color) => highlightColors.TryAdd(id, color);

    // удаляем только связь с выбранной рамкой, база профилей остается у хранилища
    public bool RemoveHighlight(Guid id) => highlightColors.Remove(id);

    // обновляем цвет существующей цели по ее ID
    public void SetHighlightColor(Guid id, Color color) {
        if (highlightColors.ContainsKey(id)) {
            highlightColors[id] = color;
        }
    }

    // проверяем принятый результат общего сравнения перед выбором рамки и статуса
    public bool IsHighlighted(RecognizedFace face) => HighlightEnabled &&
        face.Match.Profile is { } profile && highlightColors.ContainsKey(profile.Id);

    // у выбранной рамки приоритет подсветки, остальные видны только при обычной обработке
    public Color? FrameColor(RecognizedFace face, FaceVideoResult result) {
        if (HighlightEnabled && face.Match.Profile is { } match && highlightColors.TryGetValue(match.Id, out Color highlight)) {
            return HighlightUsesProfileColors ? highlight : HighlightColor;
        }
        if (!RecognitionEnabled || RecognitionWithProfiles && !result.ShowLabels) {
            return null;
        }
        if (!RecognitionWithProfiles || ColorMode == FaceFrameColorMode.Common) {
            return CommonColor;
        }
        return face.Match.Profile is null ? UnknownColor : KnownColor;
    }

    // скрытая подпись не попадает ни на кадр, ни в его доступное имя
    public string? Label(RecognizedFace face, FaceVideoResult result) {
        if (!RecognitionEnabled || !RecognitionWithProfiles || !result.ShowLabels || result.EmptyCatalogue) {
            return null;
        }
        if (face.Match.Profile is { } profile) {
            return ShowProfileNames ? profile.Name : null;
        }
        return ShowUnknownLabels ? "Неизвестное лицо" : null;
    }
}
