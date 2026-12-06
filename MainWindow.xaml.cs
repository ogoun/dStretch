using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace NasaApp;

public partial class MainWindow : Window
{
    private const double DefaultScale = 15.0;
    private const double DefaultXplorS1 = -0.55;
    private const double DefaultXplorS2 = -0.55;

    private BitmapSource? _sourceImage;
    private BitmapSource? _resultImage;
    private byte[]? _sourcePixels;
    private byte[]? _resultPixels;
    private string _sourceName = "image";
    private string _resultFileSuffix = "_dstretch";
    private bool _isProcessing;
    private bool _isSynchronizingSettings;

    public MainWindow()
    {
        InitializeComponent();
        UpdateSettingsState();
    }

    private void LoadButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "Выберите изображение",
            Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif|PNG|*.png|JPEG|*.jpg;*.jpeg|BMP|*.bmp|TIFF|*.tif;*.tiff|GIF|*.gif|Все файлы|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            BitmapImage loadedImage = new();
            loadedImage.BeginInit();
            loadedImage.CacheOption = BitmapCacheOption.OnLoad;
            loadedImage.UriSource = new Uri(dialog.FileName, UriKind.Absolute);
            loadedImage.EndInit();
            loadedImage.Freeze();

            FormatConvertedBitmap converted = new(loadedImage, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            int stride = checked(converted.PixelWidth * 4);
            byte[] pixels = new byte[checked(stride * converted.PixelHeight)];
            converted.CopyPixels(pixels, stride, 0);

            _sourceImage = converted;
            _sourcePixels = pixels;
            _sourceName = Path.GetFileNameWithoutExtension(dialog.FileName);
            OriginalImage.Source = converted;
            OriginalPlaceholder.Visibility = Visibility.Collapsed;
            SourceDetailsText.Text = $"{Path.GetFileName(dialog.FileName)} · {converted.PixelWidth} × {converted.PixelHeight} px";
            ClearResult();
            ProcessButton.IsEnabled = true;
            StatusText.Text = "Изображение загружено. Можно запускать обработку.";
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or OverflowException)
        {
            MessageBox.Show(this, $"Не удалось открыть изображение.\n\n{exception.Message}",
                "Ошибка загрузки", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "Файл не загружен.";
        }
    }

    private async void ProcessButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceImage is null || _sourcePixels is null || _isProcessing)
            return;

        DStretchMode mode = XplorModeRadio.IsChecked == true ? DStretchMode.Xplor : DStretchMode.Rgb;
        double scale = DefaultScale;
        double xplorS1 = DefaultXplorS1;
        double xplorS2 = DefaultXplorS2;
        if (mode == DStretchMode.Xplor
            && (!TryParseNumber(ScaleTextBox.Text, out scale)
                || !TryParseNumber(XplorS1TextBox.Text, out xplorS1)
                || !TryParseNumber(XplorS2TextBox.Text, out xplorS2)
                || scale <= 0
                || xplorS1 < -1.0 || xplorS1 > 1.0
                || xplorS2 < -1.0 || xplorS2 > 1.0))
        {
            MessageBox.Show(this,
                "Введите положительный масштаб и параметры S1/S2 в диапазоне от -1 до 1.",
                "Проверьте настройки", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetProcessingState(true);
        StatusText.Text = mode == DStretchMode.Xplor
            ? "Вычисляются матрицы YRD, YBK, YRE и YYE…"
            : "Вычисляются ковариационная матрица и собственные векторы…";
        Stopwatch stopwatch = Stopwatch.StartNew();

        try
        {
            BitmapSource source = _sourceImage;
            byte[] pixels = _sourcePixels;
            DStretchResult result = await Task.Run(() =>
                DStretchProcessor.Process(
                    pixels, source.PixelWidth, source.PixelHeight, mode, scale, xplorS1, xplorS2));

            int stride = source.PixelWidth * 4;
            WriteableBitmap output = new(
                source.PixelWidth,
                source.PixelHeight,
                source.DpiX > 0 ? source.DpiX : 96,
                source.DpiY > 0 ? source.DpiY : 96,
                PixelFormats.Bgra32,
                null);
            output.WritePixels(new Int32Rect(0, 0, source.PixelWidth, source.PixelHeight), result.Pixels, stride, 0);
            output.Freeze();

            _resultPixels = result.Pixels;
            _resultImage = output;
            _resultFileSuffix = mode == DStretchMode.Xplor
                ? FormattableString.Invariant($"_xp{xplorS1:0.##}_{xplorS2:0.##}")
                : "_dstretch";
            string modeName = mode == DStretchMode.Xplor ? "Xplor" : "RGB";
            ResultImage.Source = output;
            ResultPlaceholder.Visibility = Visibility.Collapsed;
            ResultDetailsText.Text = $"{source.PixelWidth} × {source.PixelHeight} px · {modeName} · {stopwatch.Elapsed.TotalSeconds:0.00} с";
            SaveButton.IsEnabled = true;
            StatusText.Text = $"Готово: {modeName}. Статистика рассчитана по {result.SampleCount:N0} пикселям.";
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or ArgumentException
            or OverflowException)
        {
            MessageBox.Show(this, exception.Message, "Обработка невозможна",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusText.Text = "Обработка не выполнена.";
        }
        finally
        {
            stopwatch.Stop();
            SetProcessingState(false);
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_resultImage is null || _resultPixels is null)
            return;

        SaveFileDialog dialog = new()
        {
            Title = "Скачать результат",
            FileName = $"{_sourceName}{_resultFileSuffix}.png",
            DefaultExt = ".png",
            Filter = "PNG|*.png|JPEG|*.jpg;*.jpeg|BMP|*.bmp|TIFF|*.tif;*.tiff",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            BitmapEncoder encoder = Path.GetExtension(dialog.FileName).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
                ".bmp" => new BmpBitmapEncoder(),
                ".tif" or ".tiff" => new TiffBitmapEncoder(),
                _ => new PngBitmapEncoder()
            };
            encoder.Frames.Add(BitmapFrame.Create(_resultImage));
            using FileStream stream = new(dialog.FileName, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(stream);
            StatusText.Text = $"Результат сохранён: {dialog.FileName}";
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            MessageBox.Show(this, $"Не удалось сохранить результат.\n\n{exception.Message}",
                "Ошибка сохранения", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        bool alreadyDefault = XplorModeRadio.IsChecked == true
            && TryParseNumber(ScaleTextBox.Text, out double scale)
            && TryParseNumber(XplorS1TextBox.Text, out double xplorS1)
            && TryParseNumber(XplorS2TextBox.Text, out double xplorS2)
            && scale == DefaultScale
            && xplorS1 == DefaultXplorS1
            && xplorS2 == DefaultXplorS2;
        if (alreadyDefault)
            return;

        _isSynchronizingSettings = true;
        XplorModeRadio.IsChecked = true;
        ScaleSlider.Value = DefaultScale;
        XplorS1Slider.Value = DefaultXplorS1;
        XplorS2Slider.Value = DefaultXplorS2;
        ScaleTextBox.Text = FormatSettingValue(DefaultScale);
        XplorS1TextBox.Text = FormatSettingValue(DefaultXplorS1);
        XplorS2TextBox.Text = FormatSettingValue(DefaultXplorS2);
        _isSynchronizingSettings = false;
        UpdateAfterSettingsChanged();
    }

    private void SettingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsInitialized || _isProcessing || _isSynchronizingSettings)
            return;

        TextBox textBox = ReferenceEquals(sender, ScaleSlider) ? ScaleTextBox
            : ReferenceEquals(sender, XplorS1Slider) ? XplorS1TextBox
            : XplorS2TextBox;
        _isSynchronizingSettings = true;
        textBox.Text = FormatSettingValue(e.NewValue);
        _isSynchronizingSettings = false;
        UpdateAfterSettingsChanged();
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _isProcessing || _isSynchronizingSettings)
            return;

        if (ReferenceEquals(sender, ScaleTextBox))
            SyncSliderFromTextBox(ScaleTextBox, ScaleSlider);
        else if (ReferenceEquals(sender, XplorS1TextBox))
            SyncSliderFromTextBox(XplorS1TextBox, XplorS1Slider);
        else if (ReferenceEquals(sender, XplorS2TextBox))
            SyncSliderFromTextBox(XplorS2TextBox, XplorS2Slider);
        UpdateAfterSettingsChanged();
    }

    private void SyncSliderFromTextBox(TextBox textBox, Slider slider)
    {
        if (!TryParseNumber(textBox.Text, out double value))
            return;

        _isSynchronizingSettings = true;
        slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
        _isSynchronizingSettings = false;
    }

    private static string FormatSettingValue(double value) =>
        value.ToString("0.##", CultureInfo.CurrentCulture);

    private void UpdateAfterSettingsChanged()
    {
        UpdateSettingsState();
        if (_resultPixels is not null)
        {
            StatusText.Text = "Настройки изменены. Прежний результат сохранён; "
                + "нажмите «Применить DStretch» для обновления.";
        }
    }

    private void UpdateSettingsState()
    {
        bool isXplor = XplorModeRadio.IsChecked == true;
        XplorSettingsPanel.IsEnabled = isXplor && !_isProcessing;
        AlgorithmBadgeText.Text = isXplor ? "XPLOR · YXX · 8 BIT" : "RGB · PCA · 8 BIT";
        AlgorithmDetailsText.Text = isXplor
            ? "YRD / YBK / YRE / YYE → четыре матрицы → смешивание Xplor"
            : "RGB → ковариация → собственные векторы → растяжение";
    }

    private static bool TryParseNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
        || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private void SetProcessingState(bool isProcessing)
    {
        _isProcessing = isProcessing;
        LoadButton.IsEnabled = !isProcessing;
        ProcessButton.IsEnabled = !isProcessing && _sourcePixels is not null;
        SaveButton.IsEnabled = !isProcessing && _resultPixels is not null;
        SettingsPanel.IsEnabled = !isProcessing;
        UpdateSettingsState();
        Cursor = isProcessing ? System.Windows.Input.Cursors.Wait : System.Windows.Input.Cursors.Arrow;
    }

    private void ClearResult()
    {
        _resultImage = null;
        _resultPixels = null;
        ResultImage.Source = null;
        ResultPlaceholder.Visibility = Visibility.Visible;
        ResultDetailsText.Text = "Здесь появится обработанное изображение";
        SaveButton.IsEnabled = false;
    }
}
