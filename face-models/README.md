# Модели распознавания лиц

YuNet и SFace поставляются с исходниками 0.6.0 в этой папке и в ресурсах готовой `.app`. YuNet обнаруживает лица, SFace извлекает признаки для сравнения с профилями. Оба файла работают локально.

## Восстановление моделей

На первом запуске можно выбрать YuNet и SFace из списка недостающих файлов. Его можно снова открыть через «Настройки» → «Проверить модели…». Для отдельной установки откройте шестерёнку «Настройки» → «Лица · YuNet и SFace». Кнопка «Скачать модели лиц» может скачать недостающие или повреждённые файлы с OpenCV Zoo в пользовательскую папку моделей. Перед установкой проверяются размер и SHA-256. Кнопка «Проверить модели лиц» проверяет доступные файлы.

Для ручной установки скачайте оба файла с сохранением имён:

- [face_detection_yunet_2023mar.onnx](https://media.githubusercontent.com/media/opencv/opencv_zoo/f12e12798e8314f7c074a6656816c048dcc95b7a/models/face_detection_yunet/face_detection_yunet_2023mar.onnx)
- [face_recognition_sface_2021dec.onnx](https://media.githubusercontent.com/media/opencv/opencv_zoo/ba91a3b91d00d76e86540d4013f944bd6b514e39/models/face_recognition_sface/face_recognition_sface_2021dec.onnx)

Для запуска из исходников положите файлы в `face-models/` рядом с `ImageVisionApp.csproj`. Для отдельной `.app` положите файлы в `~/Library/Application Support/ImageVisionApp/face-models/`. Суммы для проверки записаны в [SHA256SUMS](SHA256SUMS). После установки повторите запуск распознавания или импорт образца.

Готовая `.app` проверяет модели в `Contents/Resources/face-models/`, сборка из исходников — в папке проекта. Пользовательский каталог подходит для обеих сборок. Ручная и автоматическая установка весов не затрагивают профили. При запуске из Git-копии используется существующая база `face-data/profiles.json`. При запуске из ZIP или отдельной `.app` на macOS база размещается в `~/Library/Application Support/ImageVisionApp/face-data/`.

## Источники и лицензии

- YuNet распространяется по лицензии MIT. [YuNet-LICENSE.txt](YuNet-LICENSE.txt)
- SFace распространяется по лицензии Apache 2.0. [SFace-LICENSE.txt](SFace-LICENSE.txt)
