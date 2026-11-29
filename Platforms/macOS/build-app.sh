#!/bin/bash
set -euo pipefail

platform_dir="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$platform_dir/../.." && pwd)"
if [[ "$(uname -s)" != Darwin || "$(uname -m)" != arm64 ]]; then
    printf '%s\n' 'Сборка этого пакета рассчитана на macOS arm64.' >&2
    exit 1
fi

app="${1:-"$repo/artifacts/macos/ImageVisionApp.app"}"
[[ "$app" = /* ]] || app="$PWD/$app"
if [[ "$app" != *.app ]]; then
    printf '%s\n' 'Укажи папку назначения с расширением .app.' >&2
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
