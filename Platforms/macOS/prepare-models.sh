#!/bin/bash
set -euo pipefail

platform_dir="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$platform_dir/../.." && pwd)"
action="${1:-}"
mode="${2:-basic}"

# подготовка использует те же загрузчики и контрольные суммы, что и окно приложения
prepare() {
    dotnet run --project "$repo/ImageVisionApp.csproj" --configuration Release \
        --artifacts-path "$repo/obj/model-setup" -- "$@"
}

case "$action" in
    build)
        if [[ "$(uname -s)" != Darwin || "$(uname -m)" != arm64 ]]; then
            printf '%s\n' 'Сборка .app рассчитана на macOS arm64.' >&2
            exit 1
        fi
        stage="$(mktemp -d "${TMPDIR:-/tmp}/imagevision-models.XXXXXXXX")"
        trap 'rm -rf -- "$stage"' EXIT
        prepare --prepare-models "$mode" "$stage"
        # обычная сборка продолжает работу, если пользователь еще может доставить модели из окна
        IMAGEVISIONAPP_ALLOW_INCOMPLETE_MODELS=1 bash "$platform_dir/build-app.sh" \
            "$repo/artifacts/macos/ImageVisionApp.app" "$stage/banknote-models" "$stage/face-models"
        ;;
    install)
        prepare --prepare-models "$mode"
        ;;
    install-dino)
        prepare --install-dino
        ;;
    *)
        printf '%s\n' 'Используйте make build, make install-models или make install-dino.' >&2
        exit 2
        ;;
esac
