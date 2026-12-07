# Grounding DINO Tiny для ImageVisionApp

Этот комплект нужен для флажка «Предварительный поиск» на экране «Распознавание купюр».

## Автоматическая установка в 0.6.1

Откройте «Настройки» → «Поиск купюр · Grounding DINO» и нажмите «Установить DINO». Приложение использует подходящий Python 3.12 или уже готовое окружение. Если подходящего интерпретатора нет, на macOS с Apple Silicon и Windows x64 приложение скачает переносимый CPython 3.12.16 из выпуска Astral Python Build Standalone `20261201`, проверит размер и SHA-256 и распакует его в пользовательскую папку DINO. [Выпуск переносимого CPython](https://github.com/astral-sh/python-build-standalone/releases/tag/20261201)

В пользовательской папке приложение подготавливает `.venv` с закреплёнными библиотеками, скачивает комплект модели, сверяет контрольные суммы и выполняет короткий офлайн-прогон. Кнопка «Проверить DINO» позволяет повторить проверку. При повреждении переносимого Python повторная установка может восстановить его и проверить существующее окружение.

На macOS пользовательская папка находится в `~/Library/Application Support/ImageVisionApp/banknote-models/grounding-dino/`, на Windows — в `%LOCALAPPDATA%\ImageVisionApp\banknote-models\grounding-dino\`. Сквозная приёмка приложения на Windows остаётся отдельной задачей.

В опубликованной версии ImageVisionApp 0.6.0 кнопке установки нужен уже установленный Python 3.12. Ниже приведены команды ручной установки для macOS.

## 1. Подготовить Python

Если Python 3.12 ещё не установлен, воспользуйтесь установщиком для macOS. [Python 3.12 для macOS](https://www.python.org/downloads/release/python-31210/)

Для готовой `.app` создайте папку в каталоге пользователя и перейдите в неё.

```sh
mkdir -p "$HOME/Library/Application Support/ImageVisionApp/banknote-models/grounding-dino"
cd "$HOME/Library/Application Support/ImageVisionApp/banknote-models/grounding-dino"
```

При запуске из исходников можно использовать тот же каталог или перейти из корня проекта в `banknote-models/grounding-dino/`. В выбранной папке создайте окружение.

```sh
python3.12 -m venv .venv
.venv/bin/python -m pip install \
  torch==2.8.0 torchvision==0.23.0 transformers==4.57.6 \
  Pillow==11.3.0 huggingface_hub==0.36.2
```

## 2. Скачать веса и конфигурацию

Приложение использует указанную ревизию модели IDEA Research. Скачайте восемь файлов в `weights/` внутри выбранной папки DINO. [Файлы ревизии Grounding DINO Tiny](https://huggingface.co/IDEA-Research/grounding-dino-tiny/tree/a2bb814dd30d776dcf7e30523b00659f4f141c71)

Оставаясь в выбранной папке DINO, выполните команду загрузки. [Справка Hugging Face CLI](https://huggingface.co/docs/huggingface_hub/en/guides/cli#download-files)

```sh
.venv/bin/hf download IDEA-Research/grounding-dino-tiny \
  model.safetensors config.json preprocessor_config.json \
  tokenizer.json tokenizer_config.json added_tokens.json \
  special_tokens_map.json vocab.txt \
  --revision a2bb814dd30d776dcf7e30523b00659f4f141c71 \
  --local-dir weights
```

Для ручной загрузки используйте ту же страницу ревизии и сохраните перечисленные файлы с исходными именами прямо в `weights/`. Главный файл доступен по отдельной ссылке. [Скачать model.safetensors](https://huggingface.co/IDEA-Research/grounding-dino-tiny/resolve/a2bb814dd30d776dcf7e30523b00659f4f141c71/model.safetensors?download=true)

## 3. Проверить комплект

Из той же папки выполните `shasum -a 256 weights/model.safetensors`. Ожидаемый SHA-256 содержится в [скрипте детектора](../../integration/banknote-detector/detect.py).

```text
1a2412ef99bd74bcd3c2a246fa1e48581f8889a1300c9051974741314fc042f3
```

Откройте фото купюры в ImageVisionApp и выберите установленный чекпоинт ResNet-18. В 0.6.1 флажок «Предварительный поиск» находится в шестерёнке после «Распознать». Окружение `.venv/` и папка `weights/` хранятся локально и исключены из Git.
