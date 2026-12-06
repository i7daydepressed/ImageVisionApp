.PHONY: build install-models install-dino

MODEL_MODE = $(if $(filter 1,$(WITH_DINO)),with-dino,basic)

build:
	bash Platforms/macOS/prepare-models.sh build $(MODEL_MODE)

install-models:
	bash Platforms/macOS/prepare-models.sh install $(MODEL_MODE)

install-dino:
	bash Platforms/macOS/prepare-models.sh install-dino
