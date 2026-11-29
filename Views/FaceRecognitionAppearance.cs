using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Avalonia.Media;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed class FaceRecognitionAppearance {
    private ImmutableDictionary<Guid, Color> highlightColors = ImmutableDictionary<Guid, Color>.Empty;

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
    public bool AddHighlight(Guid id, Color color) {
        if (highlightColors.ContainsKey(id)) {
            return false;
        }
        highlightColors = highlightColors.Add(id, color);
        return true;
    }

    // удаляем только связь с выбранной рамкой, база профилей остается у хранилища
    public bool RemoveHighlight(Guid id) {
        var updated = highlightColors.Remove(id);
        bool removed = !ReferenceEquals(updated, highlightColors);
        highlightColors = updated;
        return removed;
    }

    // обновляем цвет существующей цели по ее ID
    public void SetHighlightColor(Guid id, Color color) {
        if (highlightColors.ContainsKey(id)) {
            highlightColors = highlightColors.SetItem(id, color);
        }
    }

    // проверяем принятый результат общего сравнения перед выбором рамки и статуса
    public bool IsHighlighted(RecognizedFace face) => HighlightEnabled &&
        face.Match.Profile is { } profile && highlightColors.ContainsKey(profile.Id);

    // фиксируем параметры и ссылку на неизменяемую карту цветов для кадра или всего экспорта
    public FaceAppearanceSnapshot Capture() => new(RecognitionEnabled, RecognitionWithProfiles, HighlightEnabled,
        HighlightUsesProfileColors, HighlightColor, highlightColors, ShowProfileNames, ShowUnknownLabels,
        ColorMode, CommonColor, KnownColor, UnknownColor);
}
