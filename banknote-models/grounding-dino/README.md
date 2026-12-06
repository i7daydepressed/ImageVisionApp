# Grounding DINO Tiny для ImageVisionApp

Этот комплект нужен для флажка «Предварительный поиск» на экране «Распознавание купюр». В ImageVisionApp проверен комплект для macOS arm64 и Python 3.12.

В ImageVisionApp откройте шестерёнку «Настройки» и карточку «Поиск купюр · Grounding DINO». Кнопка «Установить DINO» подготовит локальный комплект при наличии Python 3.12. Кнопка «Проверить DINO» проверяет библиотеки и файлы и выполняет короткий офлайн-прогон. Ниже описана ручная установка.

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

Откройте фото купюры в ImageVisionApp, выберите установленный чекпоинт ResNet-18 и включите «Предварительный поиск». Окружение `.venv/` и папка `weights/` хранятся локально и исключены из Git.
