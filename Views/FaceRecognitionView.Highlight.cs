using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed partial class FaceRecognitionView {
    private readonly MenuFlyout highlightPicker = new();
    private readonly ListBox highlightTargets = new() { MaxHeight = 112 };
    private readonly Button removeHighlight = new() { Content = "Убрать выбранный профиль" };
    private readonly ComboBox highlightTargetColor = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button randomHighlightColor = new() { Content = "Случайный цвет" };
    private readonly TextBlock highlightCatalogueNotice = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly List<ProfileOption> highlightSelection = [];
    private object? highlightPickerRequest;
    private bool highlightParametersExpanded;
    private bool changingTargetColor;
    private bool profileOptionsLoaded;
    private bool profileOptionsFailed;
    private ProfileOption[] profileOptions = [];
    private string? profileOptionsError;
    private Task profileOptionsRead = Task.CompletedTask;
    private CancellationTokenSource? stopProfileOptions;

    // подсветка имеет свой переключатель, выбор целей и независимые цвета
    private StackPanel CreateHighlightControls() {
        FaceRecognitionAppearance appearance = preview.Appearance;
        var enabled = new CheckBox { Content = "Подсветка профилей" };
        var settings = new Button { Content = "Параметры", VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(settings, "Параметры подсветки профилей");
        Grid method = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4, Children = { enabled } };
        Grid.SetColumn(settings, 1);
        method.Children.Add(settings);

        const string addLabel = "＋ Добавить обнаруживаемый профиль";
        var add = new Button { Content = new TextBlock { Text = addLabel, TextWrapping = TextWrapping.Wrap },
            HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(add, addLabel);
        add.Click += async (_, _) => await OpenHighlightPickerAsync(add);
        AutomationProperties.SetName(highlightTargets, "Выбранные профили подсветки");
        highlightTargets.SelectionChanged += (_, _) => ShowHighlightSelection();
        removeHighlight.Click += (_, _) => RemoveHighlightTarget();
        var colorMode = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Один цвет для всех", "Отдельные цвета" }, SelectedIndex = 0 };
        AutomationProperties.SetName(colorMode, "Режим цвета подсветки");
        Grid common = CreateColorRow("Общий цвет", "Общий цвет подсветки", appearance.HighlightColor,
            color => appearance.HighlightColor = color);
        ConfigureColorPicker(highlightTargetColor, "Цвет выбранной рамки", Colors.Turquoise);
        Grid own = SettingRow("Цвет профиля", highlightTargetColor);
        StackPanel individual = new() { IsVisible = false, Spacing = 5, Children = { own, randomHighlightColor } };
        colorMode.SelectionChanged += (_, _) => {
            appearance.HighlightUsesProfileColors = colorMode.SelectedIndex == 1;
            common.IsVisible = !appearance.HighlightUsesProfileColors;
            individual.IsVisible = appearance.HighlightUsesProfileColors;
            preview.RefreshAppearance();
        };
        highlightTargetColor.SelectionChanged += (_, _) => {
            if (!changingTargetColor && highlightTargets.SelectedItem is ProfileOption profile &&
                highlightTargetColor.SelectedItem is ColorOption option) {
                appearance.SetHighlightColor(profile.Id, option.Color);
                preview.RefreshAppearance();
            }
        };
        randomHighlightColor.Click += (_, _) => {
            if (highlightTargets.SelectedItem is ProfileOption profile) {
                appearance.SetHighlightColor(profile.Id, RandomHighlightColor(appearance.HighlightedProfiles[profile.Id]));
                ShowHighlightSelection();
                preview.RefreshAppearance();
            }
        };
        StackPanel parameters = new() { Spacing = 5, IsVisible = false, Children = {
            add, highlightTargets, removeHighlight, highlightCatalogueNotice,
            new TextBlock { Text = "Цвет рамок", FontWeight = FontWeight.SemiBold }, colorMode, common, individual
        }};
        settings.Click += (_, _) => {
            parameters.IsVisible = highlightParametersExpanded = !highlightParametersExpanded;
            if (!highlightParametersExpanded) {
                highlightPickerRequest = null;
                highlightPicker.Hide();
            }
            RefreshHighlightProfiles();
        };
        enabled.IsCheckedChanged += (_, _) => {
            FaceRecognitionMode? previous = InferenceMode;
            appearance.HighlightEnabled = enabled.IsChecked == true;
            RefreshHighlightProfiles();
            ApplyMethods(previous);
        };
        ShowHighlightSelection();
        return new StackPanel { Spacing = 5, Children = { method, parameters } };
    }

    // читаем список до открытия, тк открытое меню платформы уже измерило содержимое
    private async Task OpenHighlightPickerAsync(Button opener) {
        if (!active || highlightPickerRequest is not null || highlightPicker.IsOpen) {
            return;
        }
        object request = new();
        highlightPickerRequest = request;
        profileOptionsFailed = false;
        try {
            RefreshHighlightProfiles();
            await profileOptionsRead;
            if (ReferenceEquals(highlightPickerRequest, request)) {
                // могла завершиться отмененная загрузка от предыдущего открытия
                RefreshHighlightProfiles();
                await profileOptionsRead;
                if (ReferenceEquals(highlightPickerRequest, request) && opener.IsEffectivelyVisible) {
                    BuildHighlightPicker();
                    highlightPicker.ShowAt(opener);
                }
            }
        }
        finally {
            if (ReferenceEquals(highlightPickerRequest, request)) {
                highlightPickerRequest = null;
                RefreshHighlightProfiles();
            }
        }
    }

    // меню показывает только еще не выбранные ID и закрывается сразу после одной записи
    private void BuildHighlightPicker() {
        highlightPicker.Items.Clear();
        ProfileOption[] options = profileOptions
            .Where(profile => !preview.Appearance.HighlightedProfiles.ContainsKey(profile.Id)).ToArray();
        if (options.Length == 0) {
            string message = profileOptionsError ?? (!profileOptionsLoaded ? "Читаем список профилей…" :
                profileOptions.Length == 0 ? "Список профилей пуст." : "Все профили уже выбраны.");
            highlightPicker.Items.Add(new MenuItem { Header = message, IsEnabled = false });
            return;
        }
        foreach (ProfileOption profile in options) {
            var row = new MenuItem { Header = profile.Name };
            row.Click += (_, _) => {
                if (active) {
                    AddHighlightTarget(profile);
                    highlightPicker.Hide();
                }
            };
            highlightPicker.Items.Add(row);
        }
    }

    // цвет назначается при добавлении, смена цели не требует пересчета готовых совпадений
    private void AddHighlightTarget(ProfileOption profile) {
        FaceRecognitionMode? previous = InferenceMode;
        if (preview.Appearance.AddHighlight(profile.Id, RandomHighlightColor(null))) {
            highlightSelection.Add(profile);
            RefreshHighlightTargets(profile.Id);
            ApplyMethods(previous);
        }
    }

    // удаляем только выбранный ID из подсветки и сохраняем соседнюю строку для ввода
    private void RemoveHighlightTarget() {
        if (highlightTargets.SelectedItem is not ProfileOption profile) {
            return;
        }
        FaceRecognitionMode? previous = InferenceMode;
        int index = highlightTargets.SelectedIndex;
        preview.Appearance.RemoveHighlight(profile.Id);
        highlightSelection.RemoveAt(index);
        Guid? next = highlightSelection.Count == 0 ? null : highlightSelection[Math.Min(index, highlightSelection.Count - 1)].Id;
        RefreshHighlightTargets(next);
        ApplyMethods(previous);
    }

    // обновление базы меняет подписи и убирает удаленные ID только после успешного чтения
    private void ReconcileHighlightTargets(ProfileOption[] available) {
        if (highlightSelection.Count == 0) {
            return;
        }
        FaceRecognitionMode? previous = InferenceMode;
        var byId = available.ToDictionary(profile => profile.Id);
        Guid? selected = (highlightTargets.SelectedItem as ProfileOption)?.Id;
        for (int index = highlightSelection.Count - 1; index >= 0; index--) {
            Guid id = highlightSelection[index].Id;
            if (byId.TryGetValue(id, out ProfileOption? updated)) {
                highlightSelection[index] = updated;
            }
            else {
                highlightSelection.RemoveAt(index);
                preview.Appearance.RemoveHighlight(id);
            }
        }
        RefreshHighlightTargets(selected);
        ApplyMethods(previous);
    }

    // сохраняем выбор той же цели, если она по-прежнему в списке
    private void RefreshHighlightTargets(Guid? selected) {
        highlightTargets.ItemsSource = highlightSelection.ToArray();
        highlightTargets.SelectedItem = highlightSelection.FirstOrDefault(profile => profile.Id == selected) ??
            highlightSelection.FirstOrDefault();
        ShowHighlightSelection();
    }

    // редактор цвета отображает сохраненный цвет цели, не назначая новый при переключении строк
    private void ShowHighlightSelection() {
        var target = highlightTargets.SelectedItem as ProfileOption;
        Color current = default;
        bool selected = target is not null && preview.Appearance.HighlightedProfiles.TryGetValue(target.Id, out current);
        highlightTargets.IsVisible = highlightSelection.Count > 0;
        removeHighlight.IsEnabled = highlightTargetColor.IsEnabled = randomHighlightColor.IsEnabled = selected;
        if (selected) {
            changingTargetColor = true;
            highlightTargetColor.SelectedItem = FrameColors.First(option => option.Color == current);
            changingTargetColor = false;
        }
    }

    // случайный цвет отличается от прежнего значения и от желтой рамки обычного метода
    private static Color RandomHighlightColor(Color? previous) {
        Color[] options = FrameColors.Select(option => option.Color)
            .Where(color => color != Colors.Gold && color != previous).ToArray();
        return options[Random.Shared.Next(options.Length)];
    }

    // читаем каталог для открываемого меню или для сверки уже выбранных целей
    private void RefreshHighlightProfiles() {
        bool refreshTargets = highlightSelection.Count > 0 && (preview.Appearance.HighlightEnabled || highlightParametersExpanded);
        if (!active || !(highlightPickerRequest is not null || refreshTargets)) {
            profileOptionsFailed = false;
            stopProfileOptions?.Cancel();
            return;
        }
        if (!profileOptionsLoaded && !profileOptionsFailed && profileOptionsRead.IsCompleted) {
            profileOptionsError = null;
            highlightCatalogueNotice.IsVisible = false;
            var stop = new CancellationTokenSource();
            stopProfileOptions = stop;
            profileOptionsRead = ReadHighlightProfilesAsync(stop);
        }
    }

    // из снимка базы оставляем в настройках только ID и имена, без сохраненных векторов
    private async Task ReadHighlightProfilesAsync(CancellationTokenSource stop) {
        try {
            ProfileOption[] profiles = await Task.Run(() => {
                stop.Token.ThrowIfCancellationRequested();
                var catalogue = FaceRecognitionSource.LoadCatalogue();
                var repeated = catalogue.GroupBy(profile => profile.Name, StringComparer.Ordinal)
                    .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
                return catalogue.Select((profile, index) => new ProfileOption(profile.Id, repeated.Contains(profile.Name)
                    ? $"№{index + 1} · {profile.Name}" : profile.Name)).ToArray();
            }, stop.Token);
            if (!stop.IsCancellationRequested) {
                profileOptionsLoaded = true;
                profileOptions = profiles;
                highlightCatalogueNotice.IsVisible = false;
                ReconcileHighlightTargets(profiles);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) {
        }
        catch (Exception error) {
            if (!stop.IsCancellationRequested) {
                profileOptionsFailed = true;
                profileOptionsError = highlightCatalogueNotice.Text = error.Message;
                highlightCatalogueNotice.IsVisible = highlightSelection.Count > 0;
            }
        }
        finally {
            bool cancelled = stop.IsCancellationRequested;
            stopProfileOptions = null;
            stop.Dispose();
            if (cancelled) {
                Dispatcher.UIThread.Post(RefreshHighlightProfiles);
            }
        }
    }

    // после посещения базы заново читаем список, а назначенные по ID цвета остаются
    private void ClearHighlightProfiles() {
        highlightPickerRequest = null;
        highlightPicker.Hide();
        stopProfileOptions?.Cancel();
        profileOptionsLoaded = false;
        profileOptionsFailed = false;
        profileOptions = [];
        profileOptionsError = null;
        highlightCatalogueNotice.IsVisible = false;
    }

    private sealed record ProfileOption(Guid Id, string Name) {
        // у одинаковых имен есть номер, а сопоставление использует ID
        public override string ToString() => Name;
    }
}
