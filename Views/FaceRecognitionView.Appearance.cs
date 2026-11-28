using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed partial class FaceRecognitionView {
    private static readonly ColorOption[] FrameColors = [
        new("Желтый", Colors.Gold), new("Бирюзовый", Colors.Turquoise), new("Зеленый", Colors.LimeGreen),
        new("Оранжевый", Colors.DarkOrange), new("Красный", Colors.OrangeRed), new("Фиолетовый", Colors.Violet),
        new("Белый", Colors.White)
    ];
    private readonly StackPanel labelOptions = new() { Spacing = 3 };
    private readonly ComboBox frameColorMode = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel commonColorOptions = new();
    private readonly StackPanel splitColorOptions = new() { Spacing = 5 };

    // цвет и подписи читают готовые совпадения и меняют только оформление предпросмотра
    private StackPanel CreateAppearanceControls() {
        FaceRecognitionAppearance appearance = preview.Appearance;
        CheckBox names = new() { Content = "Имена профилей", IsChecked = appearance.ShowProfileNames };
        CheckBox unknown = new() { Content = "Неизвестные лица", IsChecked = appearance.ShowUnknownLabels };
        names.IsCheckedChanged += (_, _) => {
            appearance.ShowProfileNames = names.IsChecked == true;
            preview.RefreshAppearance();
        };
        unknown.IsCheckedChanged += (_, _) => {
            appearance.ShowUnknownLabels = unknown.IsChecked == true;
            preview.RefreshAppearance();
        };
        labelOptions.Children.Add(names);
        labelOptions.Children.Add(unknown);

        AutomationProperties.SetName(frameColorMode, "Режим цвета рамок");
        frameColorMode.ItemsSource = new[] { "Один цвет для всех", "Известные и неизвестные" };
        frameColorMode.SelectedIndex = (int)appearance.ColorMode;
        frameColorMode.SelectionChanged += (_, _) => {
            int index = frameColorMode.SelectedIndex;
            if (index >= 0) {
                appearance.ColorMode = (FaceFrameColorMode)index;
                UpdateAppearanceControls();
                preview.RefreshAppearance();
            }
        };

        commonColorOptions.Children.Add(CreateColorRow("Общий цвет", "Общий цвет рамок", appearance.CommonColor,
            value => appearance.CommonColor = value));
        splitColorOptions.Children.Add(CreateColorRow("Цвет известных", "Цвет известных лиц", appearance.KnownColor,
            value => appearance.KnownColor = value));
        splitColorOptions.Children.Add(CreateColorRow("Цвет неизвестных", "Цвет неизвестных лиц", appearance.UnknownColor,
            value => appearance.UnknownColor = value));

        UpdateAppearanceControls();
        return new StackPanel { Spacing = 6, Children = {
            new Separator(), new TextBlock { Text = "Отображение", FontWeight = FontWeight.SemiBold },
            labelOptions, frameColorMode, commonColorOptions, splitColorOptions
        }};
    }

    // одна строка цвета меняет кисти готового слоя, сохраняя выбранный режим
    private Grid CreateColorRow(string caption, string accessibleName, Color selected, Action<Color> set) {
        ComboBox picker = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        ConfigureColorPicker(picker, accessibleName, selected);
        picker.SelectionChanged += (_, _) => {
            if (picker.SelectedItem is ColorOption option) {
                set(option.Color);
                preview.RefreshAppearance();
            }
        };
        return SettingRow(caption, picker);
    }

    // держим подпись и палитру на одной строке в узкой панели
    private static Grid SettingRow(string caption, ComboBox picker) {
        Grid row = new() { ColumnDefinitions = new ColumnDefinitions("*,148"), ColumnSpacing = 4, Children = {
            new TextBlock { Text = caption, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }
        }};
        Grid.SetColumn(picker, 1);
        row.Children.Add(picker);
        return row;
    }

    // выпадающий список показывает имя цвета и его образец
    private static void ConfigureColorPicker(ComboBox picker, string accessibleName, Color selected) {
        AutomationProperties.SetName(picker, accessibleName);
        picker.ItemTemplate = new FuncDataTemplate<ColorOption>((option, _) => {
            return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = {
                new Border { Width = 13, Height = 13, Background = new SolidColorBrush(option!.Color),
                    BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = option.Name }
            }};
        });
        picker.ItemsSource = FrameColors;
        picker.SelectedItem = FrameColors.First(option => option.Color == selected);
    }

    // показываем общий цвет или пару цветов, в режиме детекции подписи и разбивка скрыты
    private void UpdateAppearanceControls() {
        bool withProfiles = recognitionMode == FaceRecognitionMode.WithProfiles;
        bool splitColors = withProfiles && preview.Appearance.ColorMode == FaceFrameColorMode.KnownAndUnknown;
        labelOptions.IsVisible = frameColorMode.IsVisible = withProfiles;
        commonColorOptions.IsVisible = !splitColors;
        splitColorOptions.IsVisible = splitColors;
    }

    private sealed record ColorOption(string Name, Color Color) {
        // имя остается читаемым для штатного выбора и средств доступности
        public override string ToString() => Name;
    }
}
