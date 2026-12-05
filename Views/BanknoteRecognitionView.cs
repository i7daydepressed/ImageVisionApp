using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace ImageVisionApp.Views;

internal sealed class BanknoteRecognitionView : UserControl {
    // собираем отдельный экран без привязки к общему медиадокументу
    public BanknoteRecognitionView(Button back) {
        Button open = new() {
            Content = "Открыть изображение…", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left
        };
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

    // показываем места для выбранного состояния модели и трех независимых списков оценок
    private static Border CreateClassificationCard() {
        Grid configuration = new() {
            ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, MinWidth = 224,
            Children = {
                CreateConfigurationField("Модель", "Не выбрана", column: 0),
                CreateConfigurationField("Чекпоинт", "Не выбран", column: 1)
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
        results.Children.Add(CreateResultColumn("Валюта", column: 0));
        results.Children.Add(CreateResultColumn("Номинал", column: 1));
        results.Children.Add(CreateResultColumn("Версия дизайна", column: 2));

        return CreateCard(new ScrollViewer {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel {
                Spacing = 12,
                Children = {
                    header,
                    new TextBlock { Text = "Результат распознавания", FontWeight = FontWeight.SemiBold },
                    results,
                    new Expander {
                        Header = "Сведения о модели", HorizontalAlignment = HorizontalAlignment.Stretch,
                        Content = new TextBlock { Text = "Модель и чекпоинт не выбраны.", TextWrapping = TextWrapping.Wrap }
                    }
                }
            }
        });
    }

    // оставляем нейтральное состояние селектора до подключения данных модели
    private static StackPanel CreateConfigurationField(string label, string placeholder, int column) {
        ComboBox selector = new() {
            PlaceholderText = placeholder, IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(selector, label);
        StackPanel field = new() {
            Spacing = 4, Children = { new TextBlock { Text = label }, selector }
        };
        Grid.SetColumn(field, column);
        return field;
    }

    // резервируем одинаковое место для результатов каждого признака
    private static Border CreateResultColumn(string label, int column) {
        Border result = new() {
            Padding = new Thickness(8), MinHeight = 62, BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Child = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold }
        };
        Grid.SetColumn(result, column);
        return result;
    }

    // оставляем область предпросмотра пустой и держим обе команды запуска в ее заголовке
    private static Border CreatePhotoCard() {
        TextBlock title = new() {
            Text = "Изображение", FontSize = 18, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        CheckBox autoRecognize = new() {
            Content = "Автораспознавание", IsChecked = false, IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        Button recognize = new() { Content = "Распознать", IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        Grid header = new() {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8,
            Children = { title, autoRecognize, recognize }
        };
        Grid.SetColumn(autoRecognize, 1);
        Grid.SetColumn(recognize, 2);

        Border preview = CreateCard(new TextBlock {
            Text = "Откройте изображение купюры",
            TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid photo = new() {
            RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12, Children = { header, preview }
        };
        Grid.SetRow(preview, 1);
        return CreateCard(photo);
    }

    // используем рамку карточек приложения и оставляем цвета текста теме окна
    private static Border CreateCard(Control content) => new() {
        Padding = new Thickness(12), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6), Child = content
    };
}
