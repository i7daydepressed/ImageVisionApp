using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using MagickFormat = ImageMagick.MagickFormat;
using MagickImage = ImageMagick.MagickImage;
using OrientationType = ImageMagick.OrientationType;

namespace ImageVisionApp.Views;

internal sealed partial class BanknoteRecognitionView : UserControl {
    private readonly Window owner;
    private readonly Button open = new() {
        Content = "Открыть изображение…", HorizontalAlignment = HorizontalAlignment.Left
    };
    private readonly Image photoPreview = new() { Name = "BanknotePhotoPreview", Stretch = Stretch.Uniform };
    private readonly BanknotePhotoOutline photoOutline = new() {
        Name = "BanknotePhotoOutline", IsHitTestVisible = false
    };
    private readonly TextBlock emptyPhoto = new() {
        Name = "BanknoteEmptyPhoto", Text = "Откройте изображение купюры",
        TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock photoFileName = new() {
        Name = "BanknotePhotoFileName", IsVisible = false, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock photoStatus = new() {
        Name = "BanknotePhotoStatus", IsVisible = false, TextWrapping = TextWrapping.Wrap,
        MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private CancellationTokenSource? photoLoad;
    private bool ownerClosed;

    // собираем отдельный экран и привязываем ресурсы фото к сроку жизни окна
    public BanknoteRecognitionView(Window owner, Button back) {
        this.owner = owner;
        owner.Closed += (_, _) => ReleasePhoto();
        open.Click += async (_, _) => await PickPhotoAsync();
        ConfigureRecognition();
        if (owner is MainWindow main) {
            main.StartupModelsUpdated += () => {
                if (IsEffectivelyVisible) {
                    RefreshAndStartPendingRecognition();
                }
            };
        }
        AutomationProperties.SetName(photoPreview, "Предпросмотр фото купюры");
        Grid toolbar = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { open, back } };
        Grid.SetColumn(back, 1);

        Border classification = CreateClassificationCard();
        Border photo = CreatePhotoCard();
        Grid cards = new() {
            ColumnDefinitions = new ColumnDefinitions("41*,59*"), ColumnSpacing = 12, Children = { classification, photo }
        };
        Grid.SetColumn(photo, 1);

        Content = new Grid {
            Margin = new Thickness(12), RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12,
            Children = { toolbar, cards }
        };
        Grid.SetRow(cards, 1);
    }

    // публикуем имя и растровый предпросмотр только после успешной загрузки файла
    private async Task PickPhotoAsync() {
        if (ownerClosed || photoLoad is not null) {
            return;
        }

        using CancellationTokenSource load = new();
        photoLoad = load;
        open.IsEnabled = false;
        IReadOnlyList<IStorageFile>? files = null;
        Bitmap? candidate = null;
        try {
            files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = "Открыть изображение купюры", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Изображения (JPEG, PNG, WebP)") {
                    Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp"]
                }]
            });
            if (ownerClosed || files.Count == 0) {
                return;
            }

            IStorageFile file = files[0];
            string name = file.Name;
            var loaded = await LoadPhotoPreviewAsync(file, load.Token);
            candidate = loaded.Preview;
            if (ownerClosed) {
                return;
            }

            Bitmap? previous = photoPreview.Source as Bitmap;
            photoPreview.Source = candidate;
            candidate = null;
            photoFileName.Text = name;
            photoFileName.IsVisible = true;
            emptyPhoto.IsVisible = false;
            photoStatus.IsVisible = false;
            photoBytes = loaded.EncodedPhoto;
            InvalidateRecognition();
            RefreshAndStartPendingRecognition();
            previous?.Dispose();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) {
            // чтение отменяется при закрытии окна купюр
        }
        catch (Exception error) {
            if (!ownerClosed) {
                photoStatus.Text = $"Не удалось открыть изображение. {error.Message}";
                photoStatus.IsVisible = true;
            }
        }
        finally {
            photoLoad = null;
            open.IsEnabled = !ownerClosed;
            candidate?.Dispose();
            if (files is not null) {
                foreach (IStorageFile file in files) {
                    file.Dispose();
                }
            }
        }
    }

    // дочитываем поток выбора и декодируем весь снимок вне потока интерфейса
    private static async Task<(byte[] EncodedPhoto, Bitmap Preview)> LoadPhotoPreviewAsync(IStorageFile file, CancellationToken token) {
        using MemoryStream bytes = new();
        await using (Stream source = await file.OpenReadAsync()) {
            await source.CopyToAsync(bytes, token);
        }
        byte[] encodedPhoto = bytes.ToArray();
        Bitmap preview = await Task.Run(() => {
            // применяем ту же ориентацию, в которой детектор возвращает координаты
            using MagickImage photo = new();
            photo.Ping(encodedPhoto);
            byte[] previewBytes = encodedPhoto;
            if (photo.Orientation is not (OrientationType.Undefined or OrientationType.TopLeft)) {
                photo.Read(encodedPhoto);
                photo.AutoOrient();
                previewBytes = photo.ToByteArray(MagickFormat.Png);
            }

            token.ThrowIfCancellationRequested();
            using MemoryStream source = new(previewBytes, writable: false);
            return new Bitmap(source);
        }, token);
        return (encodedPhoto, preview);
    }

    // отменяем чтение и освобождаем снимок только при закрытии всего окна
    private void ReleasePhoto() {
        ownerClosed = true;
        photoLoad?.Cancel();
        recognitionRun?.Cancel();
        modelDownload?.Cancel();
        automaticRecognitionPending = false;
        photoBytes = null;
        Bitmap? previous = photoPreview.Source as Bitmap;
        photoPreview.Source = null;
        photoOutline.ShowBox(null);
        previous?.Dispose();
    }

    // размещаем выбор модели и три независимых списка оценок рядом с предпросмотром
    private Border CreateClassificationCard() {
        Grid configuration = new() {
            ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, MinWidth = 224,
            Children = {
                CreateConfigurationField("Модель", modelSelector, column: 0),
                CreateConfigurationField("Чекпоинт", checkpointSelector, column: 1)
            }
        };
        // переносим оба поля одной группой, когда заголовок и поля не помещаются в строку
        WrapPanel header = new() {
            ItemSpacing = 12, LineSpacing = 8,
            Children = {
                new TextBlock {
                    Text = "Классификация банкнот", FontSize = 18, FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                },
                configuration
            }
        };
        Grid results = new() { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 8 };
        results.Children.Add(CreateResultColumn("Валюта", currencyScores, column: 0));
        results.Children.Add(CreateResultColumn("Номинал", denominationScores, column: 1));
        results.Children.Add(CreateResultColumn("Версия дизайна", new StackPanel {
            Spacing = 8, Children = { designResult, designCaption, designScores }
        }, column: 2));

        return CreateCard(new ScrollViewer {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel {
                Spacing = 12,
                Children = {
                    header,
                    new TextBlock { Text = "Результат распознавания", FontWeight = FontWeight.SemiBold },
                    results,
                    resultSummary,
                    CreateCard(new StackPanel {
                        Spacing = 8,
                        Children = {
                            new TextBlock { Text = "Сведения о модели", FontWeight = FontWeight.SemiBold },
                            modelDetails
                        }
                    })
                }
            }
        });
    }

    // сохраняем видимую подпись и имя для клавиатурного и экранного доступа к выбору
    private static StackPanel CreateConfigurationField(string label, ComboBox selector, int column) {
        AutomationProperties.SetName(selector, label);
        StackPanel field = new() {
            Spacing = 4, Children = { new TextBlock { Text = label }, selector }
        };
        Grid.SetColumn(field, column);
        return field;
    }

    // выстраиваем подпись и оценки каждого признака в отдельной колонке
    private static Border CreateResultColumn(string label, Control values, int column) {
        Border result = new() {
            Padding = new Thickness(8), MinHeight = 62, BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Child = new StackPanel {
                Spacing = 8,
                Children = {
                    new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold },
                    values
                }
            }
        };
        Grid.SetColumn(result, column);
        return result;
    }

    // показываем локальное фото под командами распознавания
    private Border CreatePhotoCard() {
        TextBlock title = new() {
            Text = "Изображение", FontSize = 18, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        WrapPanel actions = new() {
            HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 4,
            Children = { autoRecognize, recognize, CreateRecognitionSettingsButton() }
        };
        Grid header = new() {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8,
            Children = { title, actions }
        };
        Grid.SetColumn(actions, 1);

        Border preview = CreateCard(new Grid { Children = { photoPreview, photoOutline, emptyPhoto } });
        header.Margin = new Thickness(0, 0, 0, 12);
        photoFileName.Margin = new Thickness(0, 8, 0, 0);
        photoStatus.Margin = new Thickness(0, 4, 0, 0);
        StackPanel feedback = new() {
            Children = { photoFileName, photoStatus, dinoSetupStatus, recognitionStatus, recognitionError,
                CreateModelInstallationControls() }
        };
        Grid photo = new() {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children = { header, preview, feedback }
        };
        Grid.SetRow(preview, 1);
        Grid.SetRow(feedback, 2);
        return CreateCard(photo);
    }

    private Button CreateRecognitionSettingsButton() {
        Button button = new() {
            Name = "BanknoteRecognitionSettings", Content = "⚙", VerticalAlignment = VerticalAlignment.Center,
            Flyout = new Flyout {
                Placement = PlacementMode.BottomEdgeAlignedRight,
                Content = new ScrollViewer {
                    MaxHeight = 400,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = new StackPanel {
                        Width = 300, Spacing = 8,
                        Children = {
                            CreateRecognitionOption(preliminarySearch,
                                "Grounding DINO выделяет купюру на фото. Если область найдена, модель получает обрезку с запасом 7 % с каждой стороны."),
                            CreateRecognitionOption(rotationAveraging,
                                "Улучшение 3 усредняет оценки валюты и номинала по четырём поворотам найденной купюры. Дизайн определяется по исходной обрезке. Для полного фото используется один проход.")
                        }
                    }
                }
            }
        };
        ToolTip.SetTip(button, "Настройки распознавания");
        AutomationProperties.SetName(button, "Настройки распознавания");
        return button;
    }

    private static Border CreateRecognitionOption(CheckBox option, string description) => CreateCard(new StackPanel {
        Spacing = 4,
        Children = {
            option,
            new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap }
        }
    });

    // используем рамку карточек приложения и оставляем цвета текста теме окна
    private static Border CreateCard(Control content) => new() {
        Padding = new Thickness(12), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6), Child = content
    };
}
