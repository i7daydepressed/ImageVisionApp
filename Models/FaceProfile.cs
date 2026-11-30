using System;
using System.Collections.Generic;
using System.Linq;
using ImageVisionApp.Services;

namespace ImageVisionApp.Models;

internal sealed class FaceProfileSample {
    public long Number { get; }
    public string? Name { get; }
    public IReadOnlyList<float> Values { get; }
    public FaceSamplePhoto? SourcePhoto { get; }
    public string Label => Name ?? $"Образец {Number}";

    // номер постоянный, а вектор доступен только для чтения
    internal FaceProfileSample(long number, string? name, float[] values, FaceSamplePhoto? sourcePhoto = null) {
        Number = number;
        Name = name;
        Values = Array.AsReadOnly(values);
        SourcePhoto = sourcePhoto;
    }
}

internal sealed record FaceSampleInput(FaceEmbedding Embedding, string? Name, FaceSamplePhoto? SourcePhoto = null);

internal sealed record FaceSamplePhoto(string Path, int Width, int Height, FaceBounds Bounds) {
    // проверяем абсолютный путь без обращения к диску, в том числе если базу открыли в другой системе
    internal static bool IsAbsoluteLocalPath(string? path) {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0 || path.StartsWith("//", StringComparison.Ordinal)) {
            return false;
        }
        return path[0] == '/' || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
            path[2] is '/' or '\\';
    }

    // чужой формат пути не мешает читать вектор, но его нельзя открыть в текущей системе
    internal static bool CanOpenPath(string? path) =>
        path is not null && IsAbsoluteLocalPath(path) && System.IO.Path.IsPathFullyQualified(path);

    // рамка хранится в координатах уже ориентированного исходника
    internal bool HasValidBounds() => Width > 0 && Height > 0 && Bounds.Left >= 0 && Bounds.Top >= 0 &&
        Bounds.Right > Bounds.Left && Bounds.Bottom > Bounds.Top && Bounds.Right <= Width && Bounds.Bottom <= Height;
}

internal sealed class FaceProfile {
    public Guid Id { get; }
    public string Name { get; }
    public IReadOnlyList<FaceProfileSample> Samples { get; }
    public FaceProfileAvatarPattern? StoredAvatar { get; }

    // выдаем только значения образцов, сохраняя массивы внутри снимка
    internal FaceProfile(Guid id, string name, IEnumerable<FaceProfileSample> samples,
        FaceProfileAvatarPattern? storedAvatar) {
        Id = id;
        Name = name;
        Samples = Array.AsReadOnly(samples.ToArray());
        StoredAvatar = storedAvatar;
    }
}
