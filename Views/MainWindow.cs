using System;
using System.Linq.Expressions;
using Avalonia;
using Avalonia.Controls;
using System.ComponentModel;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ImageVisionApp.ViewModels;
using ImageVisionApp.Models;

namespace ImageVisionApp.Views;

public partial class MainWindow : Window {

    private readonly ContentControl pageHost = new ContentControl();
    private ScrollViewer? simplePage;
    private Border? videoPlaybackHost;

    private readonly HistogramPanel histogramPanel = new HistogramPanel();
    private readonly HistogramPanel advancedHistogramPanel = new HistogramPanel();
    private MainViewModel? histogramViewModel;

    public MainWindow() {// создаем окно
        Title = "Обработка изображений";
        Width = 1300;
        Height = 750;
        MinWidth = 1000;
        MinHeight = 600;
        Content = CreateLayout();
        DataContextChanged += MainWindow_OnDataContextChanged;
        Closing += ConfirmFacesClose;
        Closed += (_, _) => {
            mediaWindowClosed = true;
            videoExportStop?.Cancel();
            DisposeComparisonView();
            facesPage?.Deactivate();
            if (DataContext is MainViewModel viewModel) {
                viewModel.DisposeAnalysis();
                viewModel.DisposeMediaPreviews();
            }
        };
    }

    private Grid CreateLayout() {
        Grid layout = new Grid {
            RowDefinitions = new RowDefinitions("Auto,Auto,*")// ров дефенишен -
        };
        layout.Children.Add(CreateToolbar());
        videoPlaybackHost = new Border { Child = CreateVideoPlaybackControls() };
        Grid.SetRow(videoPlaybackHost, 1);
        layout.Children.Add(videoPlaybackHost);

        // осн обл
        // боковой панели оставляем 310, остальное место отдаем картинке
        Grid workspace = new Grid {
            ColumnDefinitions = new ColumnDefinitions("310,*"),
            ColumnSpacing = 12,
            Margin = new Thickness(12),
            Height = 620,
        };
        
        workspace.Children.Add(CreateSidebar());

        Control mediaPreview = CreateDocumentPreview(CreateImageTabs());
        Grid.SetColumn(mediaPreview, 1);
        workspace.Children.Add(mediaPreview);
        
        StackPanel page = new StackPanel();
        page.Children.Add(workspace);
        page.Children.Add(histogramPanel);

        ScrollViewer pageScroll = new ScrollViewer {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = page
        };

        // pageScroll уже содержит весь обычный экран: настройки, изображение и гистограммы
        // Сохраняем ссылку на эту страницу, а в окно ставим pageHost — место для текущего экрана
        // При переходе сюда подставим расширенный экран, а при возврате вернем тот же pageScroll
        // Так обычный экран не придется создавать заново
        simplePage = pageScroll;
        pageHost.Content = simplePage;
        // simplePage хранит страницу, а pageHost.Content определяет, какая страница сейчас показана
        Grid.SetRow(pageHost, 2);
        layout.Children.Add(pageHost);

        return layout;
    }

    // находит ViewModel окна и подписывается на ее изменения
    private void MainWindow_OnDataContextChanged(object? sender, EventArgs e) {
        if (histogramViewModel is not null) {//// отписываемся от прежней ViewModel, чтобы она больше не обновляла эту панель
            histogramViewModel.PropertyChanged -= HistogramViewModel_OnPropertyChanged;
            histogramViewModel.SetVideoEditorVisible(false);
            histogramViewModel.SetVideoAnalysisVisible(false);
            histogramViewModel.SetVideoForegroundVisible(false);
            histogramViewModel.DetachVideoPlayback();
        }

        histogramViewModel = DataContext as MainViewModel;
        facesPage?.UseMedia(histogramViewModel);

        if (histogramViewModel is not null) {
            histogramViewModel.PropertyChanged += HistogramViewModel_OnPropertyChanged;
            histogramViewModel.AttachVideoPlayback();
            histogramViewModel.SetVideoEditorVisible(ReferenceEquals(pageHost.Content, editingPage));
            UpdateAnalysisSection();
            histogramViewModel.SetVideoForegroundVisible(ReferenceEquals(pageHost.Content, videoForegroundPage));
        }

        histogramPanel.ShowComparison(histogramViewModel?.HistogramComparison);
        advancedHistogramPanel.ShowComparison(histogramViewModel?.HistogramComparison);
        UpdateHistogramAvailability();
        UpdateVideoForegroundDocument();
        videoFrameSaveNotice.IsVisible = false;
        UpdateVideoPlaybackControls();
    }

    // обновляет гистограммы и общую видимость двух панелей при смене документа
    private void HistogramViewModel_OnPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e) {
        if (e.PropertyName == nameof(MainViewModel.PlaybackStatus)) {
            UpdateVideoPlaybackControls();
        }

        if (e.PropertyName == nameof(MainViewModel.CanSaveCurrentVideoFrame)) {
            UpdateVideoFrameSaveButton();
        }

        if (videoExportButton.Flyout?.IsOpen == true &&
            e.PropertyName is nameof(MainViewModel.VideoPreviewRevision) or nameof(MainViewModel.VideoEditorPreviewRevision) or
                nameof(MainViewModel.VideoEditorPreviewTabIndex) or nameof(MainViewModel.AnalysisInputImage) or
                nameof(MainViewModel.AnalysisResultImage) or nameof(MainViewModel.AnalysisStatusMessage) or
                nameof(MainViewModel.VideoForegroundInputPreview) or nameof(MainViewModel.VideoForegroundPreview)) {
            UpdateVideoFrameSaveMenuItem();
        }

        if (e.PropertyName == nameof(MainViewModel.CurrentDocument)) {
            UpdateMediaSettingsAvailability();
            videoFrameSaveNotice.IsVisible = false;
            UpdateVideoFrameSaveButton();
            UpdateHistogramAvailability();
            UpdateVideoForegroundDocument();
        }

        if (e.PropertyName == nameof(MainViewModel.HistogramComparison) &&
            sender is MainViewModel viewModel) {

            histogramPanel.ShowComparison(viewModel.HistogramComparison);
            advancedHistogramPanel.ShowComparison(viewModel.HistogramComparison);
        }
    }

    // скрываем обе встроенные панели для видео и возвращаем их для фото
    private void UpdateHistogramAvailability() {
        bool showPanels = histogramViewModel?.IsVideoOpen != true;
        histogramPanel.IsVisible = showPanels;
        advancedHistogramPanel.IsVisible = showPanels;
    }

    private Border CreateToolbar() {
        // верх панель выбора картинки
        Button openButton = new Button { Content = "Открыть файл" };
        openButton.Click += OpenMediaButton_OnClick;

        TextBlock fileName = CreateBoundText(viewModel => viewModel.CurrentDocument!.FileName);
        fileName.TextTrimming = TextTrimming.CharacterEllipsis;
        fileName.Bind(IsVisibleProperty, new Binding(nameof(MainViewModel.CurrentDocument)) { Converter = ObjectConverters.IsNotNull });

        TextBlock statusText = CreateBoundText(viewModel => viewModel.StatusMessage);
        statusText.TextTrimming = TextTrimming.CharacterEllipsis;
        statusText.Bind(IsVisibleProperty, new Binding(nameof(MainViewModel.StatusMessage)) { Converter = StringConverters.IsNotNullOrEmpty });

        StackPanel fileStatus = new() {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { fileName, statusText }
        };

        Grid toolbarContent = new Grid {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 12
        };
        toolbarContent.Children.Add(openButton);
        Grid.SetColumn(fileStatus, 1);
        toolbarContent.Children.Add(fileStatus);

        StackPanel navigation = CreatePageNavigation();
        Grid.SetColumn(navigation, 2);
        toolbarContent.Children.Add(navigation);

        return new Border {
            Padding = new Thickness(12),
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = toolbarContent
        };
    }

    private ScrollViewer CreateAdvancedPage() {
        StackPanel advancedContent = new StackPanel();
        // сначала показываем очередь действий и предпросмотр изображения
        advancedContent.Children.Add(CreateAdvancedWorkspace());
        Control tools = CreateAdvancedToolsPanel();
        advancedContent.Children.Add(tools);
        // вторая панель показывает ту же пару гистограмм под инструментами
        advancedContent.Children.Add(advancedHistogramPanel);
        advancedContent.Children.Add(CreateStructuralElementCard());

        return new ScrollViewer {//скрол
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = advancedContent
        };
    }

    private Grid CreateAdvancedWorkspace() {
        Grid advancedWorkspace = new Grid {
            ColumnDefinitions = new ColumnDefinitions("260,*"),
            ColumnSpacing = 12,
            Margin = new Thickness(12),
            Height = 620
        };

        advancedWorkspace.Children.Add(CreateAdvancedQueuePanel());

        //здесь свои вкладки, но обе картинки берутся из общей MainViewModel
        TabControl advancedImageTabs = CreateImageTabs();
        advancedImageTabs.SelectedIndex = 1;

        Control mediaPreview = CreateEditorDocumentPreview(advancedImageTabs);
        Grid.SetColumn(mediaPreview, 1);
        advancedWorkspace.Children.Add(mediaPreview);

        return advancedWorkspace;
    }





    private Border CreateBrightnessCard() {
        // Поле и кнопка стоят рядом: сначала выбираем значение яркости, затем добавляем его в очередь.
        // Карточка яркости: выбранное значение, ползунок и добавление шага в очередь.
        return CreateAdjustmentCard(
            title: "Яркость",
            operationType: ImageOperationType.Brightness,
            sliderMinimum: -100,
            sliderMaximum: 100,
            initialValue: 20,
            inputMinimum: -100,
            inputMaximum: 100,
            buttonText: "Добавить яркость");
    }

    private Border CreateSaturationCard() {
        // карточка насыщенности у продвинутого режима{
        // 100% сохраняет исходные цвета, меньше 100 ослабляет их, больше 100 усиливает
        return CreateAdjustmentCard(
            title: "Насыщенность",
            operationType: ImageOperationType.Saturation,
            sliderMinimum: 0,
            sliderMaximum: 200,
            initialValue: 120,
            inputMinimum: 0,
            inputMaximum: null,
            buttonText: "Добавить насыщенность");
        //}
    }

    private Border CreateContrastCard() {
        // карточка контрастности выбирает значение для нового шага очереди
        return CreateAdjustmentCard(
            title: "Контрастность",
            operationType: ImageOperationType.Contrast,
            sliderMinimum: -100,
            sliderMaximum: 100,
            initialValue: 20,
            inputMinimum: -100,
            inputMaximum: 100,
            buttonText: "Добавить контрастность");
    }

    private Border CreateSidebar() {
        // первая страница показывает сведения об открытом файле без инструментов обработки
        return CreateScrollablePanel(CreateInformationPanel());
    }

    private static Border CreateScrollablePanel(Control content) {
        // пркртк
        return new Border {
            Padding = new Thickness(14),
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = new ScrollViewer {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = content
            }
        };
    }

    // переключаем предпросмотр вкладки между фотосравнением и общим активным видеокадром
    private static Grid CreateDocumentPreview(Control photoPreview) {
        photoPreview.Bind(IsVisibleProperty, new Binding(nameof(MainViewModel.IsVideoOpen)) { Converter = BoolConverters.Not });
        VideoPreviewImage frame = new() { Stretch = Stretch.Uniform, Margin = new Thickness(10) };
        frame.Bind(IsVisibleProperty, new Binding(nameof(MainViewModel.IsVideoOpen)));
        frame.Bind(Image.SourceProperty, CompiledBinding.Create<MainViewModel, Bitmap?>(viewModel => viewModel.VideoPreviewFrame));
        frame.Bind(VideoPreviewImage.RevisionProperty,
            CompiledBinding.Create<MainViewModel, int>(viewModel => viewModel.VideoPreviewRevision));
        return new Grid { Children = { photoPreview, frame } };
    }

    // у видео свои виды с независимыми кадрами, выбор не отправляет команды плееру
    private static Grid CreateEditorDocumentPreview(Control photoPreview) {
        photoPreview.Bind(IsVisibleProperty,
            new Binding(nameof(MainViewModel.IsVideoOpen)) { Converter = BoolConverters.Not });

        VideoPreviewImage original = new() { Stretch = Stretch.Uniform, Margin = new Thickness(10) };
        original.Bind(IsVisibleProperty, new Binding(nameof(MainViewModel.IsVideoEditorSourceReady)));
        original.Bind(Image.SourceProperty,
            CompiledBinding.Create<MainViewModel, Bitmap?>(viewModel => viewModel.VideoPreviewFrame));
        original.Bind(VideoPreviewImage.RevisionProperty,
            CompiledBinding.Create<MainViewModel, int>(viewModel => viewModel.VideoPreviewRevision));
        Grid originalPreview = new() {
            Children = { original, CreateEditorPreviewNotice(viewModel => viewModel.VideoEditorSourceNotice) }
        };

        VideoPreviewImage frame = new() { Stretch = Stretch.Uniform, Margin = new Thickness(10) };
        frame.Bind(Image.SourceProperty,
            CompiledBinding.Create<MainViewModel, Bitmap?>(viewModel => viewModel.VideoEditorPreviewFrame));
        frame.Bind(VideoPreviewImage.RevisionProperty,
            CompiledBinding.Create<MainViewModel, int>(viewModel => viewModel.VideoEditorPreviewRevision));

        Grid editedPreview = new() {
            Children = {
                frame,
                CreateEditorPreviewNotice(viewModel => viewModel.VideoEditorNotice)
            }
        };
        TabControl videoTabs = new() {
            ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center
            }),
            Items = {
                new TabItem { Header = "Оригинал", Content = originalPreview },
                new TabItem { Header = "Изменённое", Content = editedPreview }
            },
            SelectedIndex = 1
        };
        videoTabs.Bind(SelectingItemsControl.SelectedIndexProperty,
            new Binding(nameof(MainViewModel.VideoEditorPreviewTabIndex)) { Mode = BindingMode.TwoWay });
        TextBlock processingTime = CreateBoundText(viewModel => viewModel.VideoEditorVisibleProcessingTime);
        processingTime.Margin = new Thickness(10, 0);
        processingTime.VerticalAlignment = VerticalAlignment.Center;
        processingTime.Bind(IsVisibleProperty,
            new Binding(nameof(MainViewModel.VideoEditorVisibleProcessingTime)) { Converter = ObjectConverters.IsNotNull });
        Grid.SetRow(processingTime, 1);
        Grid videoPreview = new() {
            RowDefinitions = new RowDefinitions("*,30"),
            Children = { videoTabs, processingTime }
        };
        videoPreview.Bind(IsVisibleProperty, new Binding(nameof(MainViewModel.IsVideoOpen)));
        return new Grid { Children = { photoPreview, videoPreview } };
    }

    // центрируем статус поверх его вида и скрываем подпись при пустом сообщении
    private static TextBlock CreateEditorPreviewNotice(Expression<Func<MainViewModel, string?>> expression) {
        TextBlock notice = CreateBoundText(expression);
        notice.HorizontalAlignment = HorizontalAlignment.Center;
        notice.VerticalAlignment = VerticalAlignment.Center;
        notice.Bind(IsVisibleProperty, CompiledBinding.Create(expression, converter: ObjectConverters.IsNotNull));
        return notice;
    }

    private static TabControl CreateImageTabs() {
        // поле изображения
        // у каждой вкладки своя картинка, при обработке исходник не подменяем
        Image originalImage = new Image { Stretch = Stretch.Uniform };
        originalImage.Bind(Image.SourceProperty,
            CompiledBinding.Create<MainViewModel, Bitmap?>(
                viewModel => viewModel.OriginalImage));

        Image modifiedImage = new Image { Stretch = Stretch.Uniform };
        modifiedImage.Bind(Image.SourceProperty,
            CompiledBinding.Create<MainViewModel, Bitmap?>(
                viewModel => viewModel.ModifiedImage));

        return new TabControl {
            // центрирование
            ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center
            }),
            Items = {
                CreateImageTab("Оригинал", originalImage),
                CreateImageTab("Измененное", modifiedImage)
            }
        };
    }

    private static TabItem CreateImageTab(string header, Image image) {
        return new TabItem {
            Header = header,
            Content = new Border {
                Background = new SolidColorBrush(Color.Parse("#181818")),
                Padding = new Thickness(10),
                Child = image
            }
        };
    }

    private static TextBlock CreateBoundText<TValue>(
        Expression<Func<MainViewModel, TValue>> expression) {

        TextBlock textBlock = new TextBlock();
        // берем значение из DataContext, дальше обновления ловит сама привязка
        textBlock.Bind(TextBlock.TextProperty, CompiledBinding.Create(expression));
        return textBlock;
    }

    private static TextBlock CreateSectionHeading(string text) {
        return new TextBlock {
            Text = text,
            FontSize = 17,
            FontWeight = FontWeight.Bold
        };
    }

    private static Separator CreateSectionSeparator() {
        return new Separator { Margin = new Thickness(0, 8) };
    }
}
