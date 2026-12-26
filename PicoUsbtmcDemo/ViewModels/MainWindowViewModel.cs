using Avalonia.Controls;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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

namespace PicoUsbtmcDemo.ViewModels
{
    public partial class MainWindowViewModel : ViewModelBase, IDisposable
    {
        private readonly UsbtmcService? _usbtmc;
        private bool _ledState;
        private readonly ObservableCollection<ObservablePoint> _dataPoints = [];
        private readonly LineSeries<ObservablePoint> _lineSeries;
        public ObservableCollection<ISeries> Series { get; }
        public Axis[] XAxes { get; }
        public Axis[] YAxes { get; }

        public MainWindowViewModel()
            : this(null)
        {

        }

        public MainWindowViewModel(UsbtmcService? usbtmcService = null)
        {
            _usbtmc = usbtmcService;

            _lineSeries = new LineSeries<ObservablePoint>
            {
                Values = _dataPoints,
                Stroke = new SolidColorPaint(SKColors.CornflowerBlue) { StrokeThickness = 2 },
                GeometryStroke = null,
                GeometryFill = null,
                Fill = null,
                Name = "Waveform"
            };

            Series = [_lineSeries];

            XAxes =
            [
                new Axis
                {
                    Name = "Отсчёт",
                    MinStep = 1,
                    LabelsPaint = new SolidColorPaint(SKColors.Gray),
                    NamePaint = new SolidColorPaint(SKColors.DarkSlateGray)
                }
            ];

            YAxes =
            [
                new Axis
                {
                    Name = "U (В)",
                    MinLimit = -6,
                    MaxLimit = 6,
                    LabelsPaint = new SolidColorPaint(SKColors.Gray),
                    NamePaint = new SolidColorPaint(SKColors.DarkSlateGray)
                }
            ];
        }

        public void Dispose() => _usbtmc?.Dispose();

        public ObservableCollection<UsbtmcDeviceInfo> Devices { get; } = [];

        [ObservableProperty]
        private UsbtmcDeviceInfo? _selectedDevice = null;

        [ObservableProperty]
        private ComboBoxItem? _selectedWaveForm = null;

        [ObservableProperty]
        private string _statusText = "Не подключено";

        [ObservableProperty]
        private string _idnText = "";

        [ObservableProperty]
        private string _modeText = "";

        [ObservableProperty]
        private bool _connected = false;

        [ObservableProperty]
        private double _amplitude = 2.5d;

        [ObservableProperty]
        private int _periods = 3;

        [ObservableProperty]
        private int _points = 1000;

        [ObservableProperty]
        private string _ledContent = "💡 LED Вкл/Выкл";

        [ObservableProperty]
        private string _connectedContent = "Подключить";

        // ──────────────────────────── Подключение ────────────────────────────

        [RelayCommand]
        private async Task RefreshDevices(object? sender)
        {
            Devices.Clear();
            var devices = await Task.Run(() => _usbtmc?.ListDevices() ?? []);

            foreach (var d in devices)
                Devices.Add(d);

            if (devices.Count > 0)
                SelectedDevice = Devices[0];

            StatusText = devices.Count > 0
                ? $"Найдено устройств: {devices.Count}"
                : "Устройства не найдены";
        }

        [RelayCommand]
        private async Task Connect(object? sender)
        {
            if (SelectedDevice is not UsbtmcDeviceInfo info)
            {
                StatusText = "⚠ Выберите устройство";
                return;
            }

            try
            {
                if (Connected)
                {
                    _usbtmc?.Disconnect();
                    StatusText = "Не подключено";
                    IdnText = "";
                    ModeText = "Режим: —";
                    Connected = false;
                    Devices.Clear();
                    SelectedDevice = null;
                }
                else
                {
                    StatusText = "Подключение...";
                    if (_usbtmc is not null)
                    {
                        await _usbtmc.ConnectAsync(info);

                        var idn = await _usbtmc.QueryAsync("*IDN?");
                        IdnText = idn;
                        StatusText = "✅ Подключено";
                        Connected = true;
                    }
                }
            }
            catch (Exception ex)
            {
                StatusText = $"❌ Ошибка: {ex.Message}";
            }
            finally
            {
                ConnectedContent = Connected ? "Отключить" : "Подключить";
            }
        }

        // ──────────────────────────── Управление ─────────────────────────────

        [RelayCommand]
        private async Task ApplyMode(object? sender)
        {
            try
            {
                if (_usbtmc is null)
                    return;
                
                var waveform = $"{SelectedWaveForm?.Content}" switch
                {
                    "Синус (SIN)" => "SIN",
                    "Пила (SAW)" => "SAW",
                    "Меандр (SQR)" => "SQR",
                    _ => "SIN"
                };

                var amp = Amplitude.ToString("F3");
                var per = Periods;

                await _usbtmc.WriteAsync($":MODE:{waveform}:{amp}:{per}");

                var mode = await _usbtmc.QueryAsync(":MODE?");
                ModeText = $"Режим: {mode}";
                StatusText = $"✅ Режим установлен: {waveform} {amp}V {per} пер.";

            }
            catch (Exception ex)
            {
                StatusText = $"❌ {ex.Message}";
            }
        }

        [RelayCommand]
        private async Task GetData(object? sender)
        {
            try
            {
                if (_usbtmc is null)
                    return;

                var points = Points;
                StatusText = $"Загрузка {points} точек...";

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

                StatusText = $"✅ Получено {data.Length} точек | " +
                                 $"мин={data.Min():F3} макс={data.Max():F3}";
            }
            catch (Exception ex)
            {
                StatusText = $"❌ {ex.Message}";
            }
        }

        [RelayCommand]
        private async Task ToggleLed(object? sender)
        {
            try
            {
                if (_usbtmc is null)
                    return;

                _ledState = !_ledState;
                var cmd = _ledState ? "SWITCH LED ON" : "SWITCH LED OFF";

                await _usbtmc.WriteAsync(cmd);

                LedContent = _ledState ? "💡 LED Выкл" : "💡 LED Вкл";
                StatusText = $"LED: {(_ledState ? "ON" : "OFF")}";
            }
            catch (Exception ex)
            {
                StatusText = $"❌ LED: {ex.Message}";
                _ledState = !_ledState;
            }
        }

        [RelayCommand]
        private async Task Reset(object? sender)
        {
            try
            {
                if (_usbtmc is null)
                    return;

                await _usbtmc.WriteAsync("*RST");

                _ledState = false;
                LedContent = "💡 LED Вкл";
                ModeText = "Режим: SIN,1.000,1 (сброс)";
                StatusText = "✅ Устройство сброшено";

                // Очищаем график
                _dataPoints.Clear();
                YAxes[0].MinLimit = -6;
                YAxes[0].MaxLimit = 6;
            }
            catch (Exception ex)
            {
                StatusText = $"❌ Reset: {ex.Message}";
            }
        }
    }
}
