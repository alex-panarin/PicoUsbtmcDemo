using Avalonia.Controls;
using Avalonia.Interactivity;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using PicoUsbtmcDemo.Services;
using SkiaSharp;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using usbtmclib;

namespace PicoUsbtmcDemo.Views;

public partial class MainWindow : Window
{
    private readonly UsbtmcService _usbtmc = new();
    private bool _ledState;

    // Коллекция точек — одна на всё время жизни окна
    private readonly ObservableCollection<ObservablePoint> _dataPoints = new();

    // Единственная серия — создаётся один раз
    private readonly LineSeries<ObservablePoint> _lineSeries;

    public ObservableCollection<ISeries> Series { get; }
    public Axis[] XAxes { get; }
    public Axis[] YAxes { get; }

    public MainWindow()
    {
        InitializeComponent();

        // Создаём серию с привязкой к коллекции точек
        _lineSeries = new LineSeries<ObservablePoint>
        {
            Values = _dataPoints,
            Stroke = new SolidColorPaint(SKColors.CornflowerBlue) { StrokeThickness = 2 },
            GeometryStroke = null,
            GeometryFill = null,
            Fill = null,
            Name = "Waveform"
        };

        Series = new ObservableCollection<ISeries> { _lineSeries };

        XAxes = new Axis[]
        {
            new Axis
            {
                Name = "Отсчёт",
                MinStep = 1,
                LabelsPaint = new SolidColorPaint(SKColors.Gray),
                NamePaint = new SolidColorPaint(SKColors.DarkSlateGray)
            }
        };

        YAxes = new Axis[]
        {
            new Axis
            {
                Name = "U (В)",
                MinLimit = -6,
                MaxLimit = 6,
                LabelsPaint = new SolidColorPaint(SKColors.Gray),
                NamePaint = new SolidColorPaint(SKColors.DarkSlateGray)
            }
        };

        DataContext = this;
    }

    // ──────────────────────────── Подключение ────────────────────────────

    private async void OnRefreshDevices(object? sender, RoutedEventArgs e)
    {
        CmbDevices.Items.Clear();
        var devices = await Task.Run(() => _usbtmc.ListDevices());

        foreach (var d in devices)
            CmbDevices.Items.Add(d);

        if (devices.Count > 0)
            CmbDevices.SelectedIndex = 0;

        TxtStatus.Text = devices.Count > 0
            ? $"Найдено устройств: {devices.Count}"
            : "Устройства не найдены";
    }

    private async void OnConnect(object? sender, RoutedEventArgs e)
    {
        if (CmbDevices.SelectedValue is not UsbtmcDeviceInfo info)
        {
            TxtStatus.Text = "⚠ Выберите устройство";
            return;
        }

        try
        {
            BtnConnect.IsEnabled = false;
            TxtStatus.Text = "Подключение...";

            await _usbtmc.ConnectAsync(info);

            var idn = await _usbtmc.QueryAsync("*IDN?");
            TxtIdn.Text = idn;
            TxtStatus.Text = "✅ Подключено";

            SetControlsEnabled(true);
            BtnConnect.Content = "Отключить";
            BtnConnect.Click -= OnConnect;
            BtnConnect.Click += OnDisconnect;
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"❌ Ошибка: {ex.Message}";
        }
        finally
        {
            BtnConnect.IsEnabled = true;
        }
    }

    private void OnDisconnect(object? sender, RoutedEventArgs e)
    {
        _usbtmc.Disconnect();
        TxtStatus.Text = "Не подключено";
        TxtIdn.Text = "";
        TxtMode.Text = "Режим: —";
        SetControlsEnabled(false);

        BtnConnect.Content = "Подключить";
        BtnConnect.Click -= OnDisconnect;
        BtnConnect.Click += OnConnect;
    }

    // ──────────────────────────── Управление ─────────────────────────────

    private async void OnApplyMode(object? sender, RoutedEventArgs e)
    {
        try
        {
            var waveform = ((ComboBoxItem)CmbWaveform.SelectedItem!).Content switch
            {
                "Синус (SIN)" => "SIN",
                "Пила (SAW)" => "SAW",
                "Меандр (SQR)" => "SQR",
                _ => "SIN"
            };

            var amp = NumAmplitude.Value!.Value.ToString("F3");
            var per = (int)NumPeriods.Value!.Value;

            await _usbtmc.WriteAsync($":MODE:{waveform}:{amp}:{per}");

            var mode = await _usbtmc.QueryAsync(":MODE?");
            TxtMode.Text = $"Режим: {mode}";
            TxtStatus.Text = $"✅ Режим установлен: {waveform} {amp}V {per} пер.";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"❌ {ex.Message}";
        }
    }

    private async void OnGetData(object? sender, RoutedEventArgs e)
    {
        try
        {
            var points = (int)NumPoints.Value!.Value;
            TxtStatus.Text = $"Загрузка {points} точек...";
            BtnGetData.IsEnabled = false;

            var data = await _usbtmc.GetWaveformAsync(points);

            // Обновляем коллекцию точек — LiveCharts отслеживает изменения
            _dataPoints.Clear();
            for (int i = 0; i < data.Length; i++)
                _dataPoints.Add(new ObservablePoint(i, data[i]));

            // Авто-масштаб по Y
            if (data.Length > 0)
            {
                var min = data.Min();
                var max = data.Max();
                var margin = Math.Max((max - min) * 0.15, 0.5);
                YAxes[0].MinLimit = min - margin;
                YAxes[0].MaxLimit = max + margin;
            }

            // Форсируем перерисовку чарта
            Chart.InvalidateVisual();

            TxtStatus.Text = $"✅ Получено {data.Length} точек | " +
                             $"мин={data.Min():F3} макс={data.Max():F3}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"❌ {ex.Message}";
        }
        finally
        {
            BtnGetData.IsEnabled = true;
        }
    }

    private async void OnToggleLed(object? sender, RoutedEventArgs e)
    {
        try
        {
            _ledState = !_ledState;
            var cmd = _ledState ? "SWITCH LED ON" : "SWITCH LED OFF";

            await _usbtmc.WriteAsync(cmd);

            BtnLed.Content = _ledState ? "💡 LED Выкл" : "💡 LED Вкл";
            TxtStatus.Text = $"LED: {(_ledState ? "ON" : "OFF")}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"❌ LED: {ex.Message}";
            _ledState = !_ledState;
        }
    }

    private async void OnReset(object? sender, RoutedEventArgs e)
    {
        try
        {
            await _usbtmc.WriteAsync("*RST");

            _ledState = false;
            BtnLed.Content = "💡 LED Вкл";
            TxtMode.Text = "Режим: SIN,1.000,1 (сброс)";
            TxtStatus.Text = "✅ Устройство сброшено";

            // Очищаем график
            _dataPoints.Clear();
            YAxes[0].MinLimit = -6;
            YAxes[0].MaxLimit = 6;
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"❌ Reset: {ex.Message}";
        }
    }

    // ──────────────────────────── Утилиты ────────────────────────────────

    private void SetControlsEnabled(bool enabled)
    {
        BtnApply.IsEnabled = enabled;
        BtnGetData.IsEnabled = enabled;
        BtnLed.IsEnabled = enabled;
        BtnReset.IsEnabled = enabled;
    }

    protected override void OnClosed(EventArgs e)
    {
        _usbtmc.Dispose();
        base.OnClosed(e);
    }

}