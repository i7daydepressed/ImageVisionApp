#!/bin/bash
set -euo pipefail

platform_dir="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$platform_dir/../.." && pwd)"
if [[ "$(uname -s)" != Darwin || "$(uname -m)" != arm64 ]]; then
    printf '%s\n' 'Сборка этого пакета рассчитана на macOS arm64.' >&2
    exit 1
fi

if (( $# > 3 )); then
    printf '%s\n' 'Укажи путь .app, затем папки с комплектами купюр и лиц, если они подготовлены отдельно.' >&2
    exit 1
fi
app="${1:-"$repo/artifacts/macos/ImageVisionApp.app"}"
[[ "$app" = /* ]] || app="$PWD/$app"
if [[ "$app" != *.app ]]; then
    printf '%s\n' 'Укажи папку назначения с расширением .app.' >&2
    exit 1
fi
banknote_sources="$repo/banknote-models"
banknote_stage="${2:-}"
catalog="$banknote_sources/catalog.json"
if [[ -n "$banknote_stage" ]]; then
    if ! banknote_stage="$(cd -- "$banknote_stage" >/dev/null && pwd -P)"; then
        printf '%s\n' 'Не найдена папка подготовленного комплекта весов.' >&2
        exit 1
    fi
    catalog="$banknote_stage/catalog.json"
    if [[ ! -f "$catalog" ]]; then
        printf '%s\n' 'В папке подготовленного комплекта нужен catalog.json.' >&2
        exit 1
    fi
fi

face_sources="$repo/face-models"
face_stage="${3:-"$face_sources"}"
face_weights=(face_detection_yunet_2023mar.onnx face_recognition_sface_2021dec.onnx)
if [[ "${IMAGEVISIONAPP_ALLOW_INCOMPLETE_MODELS:-0}" != 1 && ( -n "$banknote_stage" || -n "${3:-}" ) &&
      ( ! -f "$face_stage/${face_weights[0]}" || ! -f "$face_stage/${face_weights[1]}" ) ]]; then
    printf '%s\n' 'Для готового комплекта укажи папку с файлами YuNet и SFace.' >&2
    exit 1
fi

parent="$(dirname "$app")"
mkdir -p "$parent" "$repo/obj"
lock="$repo/obj/macos-app-build.lock"
if ! mkdir "$lock"; then
    printf '%s\n' 'Другая сборка .app уже запущена.' >&2
    exit 1
fi
stage=""
previous=""

cleanup() {
    if [[ -n "$previous" && -d "$previous" && ! -e "$app" ]]; then
        if ! mv "$previous" "$app"; then
            printf 'Предыдущая сборка сохранена в %s\n' "$previous" >&2
            rmdir "$lock"
            return
        fi
    fi
    if [[ -n "$stage" ]]; then
        rm -rf "$stage"
    fi
    rmdir "$lock"
}
trap cleanup EXIT

stage="$(mktemp -d "$parent/.imagevision-build.XXXXXXXX")"
staged_app="$stage/ImageVisionApp.app"
previous="$stage/previous.app"

macos="$staged_app/Contents/MacOS"
mkdir -p "$macos"

dotnet publish "$repo/ImageVisionApp.csproj" -c Release -r osx-arm64 --self-contained false \
    --artifacts-path "$repo/obj/macos" -o "$macos"
xcrun clang -arch arm64 -dynamiclib -fobjc-arc -framework Foundation -framework AVFoundation \
    "$platform_dir/CameraAuthorization.m" -o "$macos/libImageVisionCameraAuth.dylib"
cp "$platform_dir/Info.plist" "$staged_app/Contents/Info.plist"
# публикуем ресурсы до подписи, без отдельного комплекта банкнот кладем только каталог и инструкции
resources="$staged_app/Contents/Resources"
banknote_resources="$resources/banknote-models"
detector_resources="$resources/integration/banknote-detector"
mkdir -p "$banknote_resources/grounding-dino" "$detector_resources"
cp "$platform_dir/ImageVisionApp.icns" "$resources/ImageVisionApp.icns"
cp "$catalog" "$banknote_resources/catalog.json"
cp "$banknote_sources/README.md" "$banknote_resources/README.md"
cp "$banknote_sources/grounding-dino/README.md" "$banknote_resources/grounding-dino/README.md"
cp -p "$repo/integration/banknote-detector/detect.py" "$detector_resources/detect.py"
if [[ -n "$banknote_stage" ]]; then
    find "$banknote_stage" -type f -name '*.onnx' -print0 >"$stage/banknote-onnx-files"
    while IFS= read -r -d '' file; do
        relative="${file#"$banknote_stage"/}"
        destination="$banknote_resources/$relative"
        mkdir -p "$(dirname "$destination")"
        cp "$file" "$destination"
    done <"$stage/banknote-onnx-files"
fi

face_resources="$resources/face-models"
mkdir -p "$face_resources"
cp "$face_sources/README.md" "$face_sources/SHA256SUMS" \
    "$face_sources/YuNet-LICENSE.txt" "$face_sources/SFace-LICENSE.txt" "$face_resources/"
for model in "${face_weights[@]}"; do
    if [[ -f "$face_stage/$model" ]]; then
        cp "$face_stage/$model" "$face_resources/"
        (cd "$face_resources" && awk -v name="$model" '$2 == name' SHA256SUMS | shasum -a 256 -c -)
    fi
done

codesign --force --deep --sign - "$staged_app"
codesign --force --sign - --entitlements "$platform_dir/Camera.entitlements" "$staged_app"
codesign --verify --deep --strict "$staged_app"

if [[ -e "$app" || -L "$app" ]]; then
    if [[ -L "$app" || ! -d "$app" ]] ||
       [[ "$(plutil -extract CFBundleIdentifier raw "$app/Contents/Info.plist" 2>/dev/null || true)" != org.imagevisionapp.desktop ]]; then
        printf 'Путь уже занят другим объектом: %s\n' "$app" >&2
        exit 1
    fi
    mv "$app" "$previous"
fi
mv "$staged_app" "$app"
printf '%s\n' "$app"
