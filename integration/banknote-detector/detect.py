#!/usr/bin/env python3
"""Локальный вход Grounding DINO для ImageVisionApp."""

import argparse
import contextlib
import hashlib
import importlib.metadata
import importlib.util
import io
import json
import math
import os
import subprocess
import sys
from pathlib import Path

PROMPT = "a banknote."
BOX_THRESHOLD = 0.40
TEXT_THRESHOLD = 0.30
THREADS = 4
MODEL_ID = "IDEA-Research/grounding-dino-tiny"
MODEL_REVISION = "a2bb814dd30d776dcf7e30523b00659f4f141c71"
WEIGHTS_SHA256 = "1a2412ef99bd74bcd3c2a246fa1e48581f8889a1300c9051974741314fc042f3"
FILE_HASHES = {
    "added_tokens.json": "909e96cb32d92ce728a01bc99850cbba26196d74115c17ebeb019275412588f2",
    "config.json": "eec82c5ab66e16df12a9a212e68ac011779927c2536cf9078658e35d85f0c67a",
    "preprocessor_config.json": "8454179ba95e2ad22947835aad7b45862a601fc0055ab88bf1ee70892d3aea60",
    "special_tokens_map.json": "b6d346be366a7d1d48332dbc9fdf3bf8960b5d879522b7799ddba59e76237ee3",
    "tokenizer.json": "d241a60d5e8f04cc1b2b3e9ef7a4921b27bf526d9f6050ab90f9267a1f9e5c66",
    "tokenizer_config.json": "d40ab645b68211910b9170d22433d43186a6ec8ee6fd10ba170524b25bf4fb56",
    "vocab.txt": "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3",
    "model.safetensors": WEIGHTS_SHA256,
}
PACKAGES = {
    "torch": "2.8.0",
    "torchvision": "0.23.0",
    "transformers": "4.57.6",
    "Pillow": "11.3.0",
    "huggingface_hub": "0.36.2",
}


# сравниваем SHA с комплектом указанной ревизии
def matches_hash(path, expected):
    if not path.is_file():
        return False
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest() == expected


# проверяем Python и возвращаем только пакеты, которых нет в нужной версии
def missing_packages():
    if sys.version_info[:2] != (3, 12) or sys.prefix == sys.base_prefix:
        raise ValueError("Grounding DINO требуется окружение .venv на Python 3.12.")
    missing = []
    for name, expected in PACKAGES.items():
        try:
            installed = importlib.metadata.version(name)
        except importlib.metadata.PackageNotFoundError:
            installed = None
        if installed != expected:
            missing.append(f"{name}=={expected}")
    return missing


# качаем недостающие файлы в рабочую папку, чтобы повторный запуск мог продолжить загрузку
def setup(weights):
    missing = missing_packages()
    if missing:
        if (weights.parent / ".venv").is_symlink():
            raise ValueError("Подключенное окружение .venv не содержит нужных версий пакетов.")
        print("Устанавливаем пакеты Python для DINO…", flush=True)
        # после отмены venv может уже запускать Python, но еще не содержать pip
        if importlib.util.find_spec("pip") is None:
            subprocess.run([sys.executable, "-I", "-B", "-m", "ensurepip", "--upgrade"], stdout=sys.stderr, check=True)
        command = [
            sys.executable, "-I", "-B", "-m", "pip", "--isolated", "--disable-pip-version-check", "--no-input",
            "install", "--index-url", "https://pypi.org/simple", "--progress-bar", "off", *missing,
        ]
        subprocess.run(command, stdout=sys.stderr, check=True)

    staging = weights.parent / ".weights-download"
    for name, expected in FILE_HASHES.items():
        target = weights / name
        if matches_hash(target, expected):
            continue
        if weights.is_symlink() or staging.is_symlink():
            raise ValueError("Папки weights и .weights-download должны находиться в каталоге установки DINO.")

        print(f"Загружаем {name} из официальной ревизии DINO…", flush=True)
        from huggingface_hub import hf_hub_download

        temporary = staging / name
        if not matches_hash(temporary, expected):
            hf_hub_download(
                repo_id=MODEL_ID, filename=name, revision=MODEL_REVISION, local_dir=staging,
                endpoint="https://huggingface.co", token=False, force_download=temporary.exists(),
            )
            if not matches_hash(temporary, expected):
                raise ValueError(f"SHA-256 загруженного {name} не совпадает с официальным комплектом DINO.")
        weights.mkdir(parents=True, exist_ok=True)
        temporary.replace(target)


# округляем наружу и оставляем правую и нижнюю границы исключающими
def enclosing_box(box, width, height):
    left, top, right, bottom = box
    return [
        min(width, max(0, math.floor(left))),
        min(height, max(0, math.floor(top))),
        min(width, max(0, math.ceil(right))),
        min(height, max(0, math.ceil(bottom))),
    ]


# загружаем локальную модель и делаем один проход на подготовленном rgb
def run_model(weights, image):
    import torch
    from transformers import AutoModelForZeroShotObjectDetection, AutoProcessor

    torch.set_num_threads(THREADS)
    torch.set_num_interop_threads(1)
    processor = AutoProcessor.from_pretrained(weights, local_files_only=True, use_fast=True, trust_remote_code=False)
    model = AutoModelForZeroShotObjectDetection.from_pretrained(
        weights, local_files_only=True, use_safetensors=True, trust_remote_code=False
    ).to("cpu").eval()

    inputs = processor(images=image, text=PROMPT, return_tensors="pt")
    with torch.inference_mode():
        outputs = model(**inputs)
        # в логитах допускаются -inf для заполнения неиспользуемых позиций текста
        if not torch.isfinite(outputs.logits).any() or not torch.isfinite(outputs.pred_boxes).all():
            raise ValueError("Модель DINO вернула некорректные значения.")
        return processor.post_process_grounded_object_detection(
            outputs,
            inputs.input_ids,
            threshold=BOX_THRESHOLD,
            text_threshold=TEXT_THRESHOLD,
            target_sizes=[(image.height, image.width)],
        )[0]


# читаем готовый rgb png, затем ищем наиболее уверенную непустую рамку в его координатах
def detect(weights, width, height):
    from PIL import Image

    if not matches_hash(weights / "model.safetensors", WEIGHTS_SHA256):
        raise ValueError("SHA-256 model.safetensors не соответствует проверенным весам Grounding DINO Tiny.")
    with Image.open(io.BytesIO(sys.stdin.buffer.read()), formats=("PNG",)) as source:
        if source.size != (width, height):
            raise ValueError("Размер входного PNG отличается от размера снимка приложения.")
        image = source.convert("RGB")
    result = run_model(weights, image)
    best = None
    best_score = -math.inf
    for tensor, value in zip(result["boxes"], result["scores"], strict=True):
        score = value.item()
        box = tensor.tolist()
        if not math.isfinite(score) or not all(math.isfinite(coordinate) for coordinate in box):
            continue
        bounds = enclosing_box(box, width, height)
        left, top, right, bottom = bounds
        if left < right and top < bottom and score > best_score:
            best, best_score = bounds, score
    return best


# проверяем пакеты и весь комплект, затем запускаем обычный проход модели на контрольном rgb
def check(weights):
    missing = missing_packages()
    if missing:
        raise ValueError(f"В окружении нужны пакеты {', '.join(missing)}.")
    for name, expected in FILE_HASHES.items():
        if not matches_hash(weights / name, expected):
            raise ValueError(f"В комплекте DINO отсутствует {name} или не совпадает его SHA-256.")
    from PIL import Image, ImageDraw

    image = Image.new("RGB", (224, 160), "#555555")
    ImageDraw.Draw(image).rectangle((24, 44, 199, 115), fill="#c4a579", outline="#594a23", width=4)
    run_model(weights, image)


# оставляем stdout для протокола и прогресса установки, ошибки передаем через stderr
def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--weights", required=True, type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--setup", action="store_true")
    mode.add_argument("--check", action="store_true")
    parser.add_argument("--width", type=int)
    parser.add_argument("--height", type=int)
    args = parser.parse_args()
    if not (args.setup or args.check) and (not args.width or not args.height or args.width < 0 or args.height < 0):
        parser.error("Для поиска требуются положительные --width и --height.")

    offline = "0" if args.setup else "1"
    os.environ.update(
        HF_HUB_OFFLINE=offline,
        TRANSFORMERS_OFFLINE=offline,
        HF_HUB_DISABLE_TELEMETRY="1",
        HF_HUB_DISABLE_PROGRESS_BARS="1",
        HF_HUB_DISABLE_IMPLICIT_TOKEN="1",
        HF_HUB_DISABLE_XET="1",
    )
    try:
        if args.setup:
            setup(args.weights)
            return 0
        with contextlib.redirect_stdout(sys.stderr):
            if args.check:
                check(args.weights)
                response = {"ok": True}
            else:
                response = {"box": detect(args.weights, args.width, args.height)}
    except ImportError as error:
        print(f"Проверьте окружение Python для Grounding DINO. {error}", file=sys.stderr)
        return 1
    except Exception as error:
        print(f"{error}", file=sys.stderr)
        return 1
    print(json.dumps(response), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
