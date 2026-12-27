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
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using usbtmclib;

namespace PicoUsbtmcDemo.ViewModels
{
    public partial class MainWindowViewModel : ViewModelBase, IDisposable
    {
        /// Пауза после остановки движения ползунков (смещение / скважность), мс
        private const int DebounceMs = 300;

        private readonly UsbtmcService? _usbtmc;
        private bool _ledState;
        private readonly LineSeries<ObservablePoint> _lineSeries;
        private CancellationTokenSource? _offsetDebounceCts;
        private CancellationTokenSource? _dutyDebounceCts;
        private bool _suppressDebounce;

        public ObservableCollection<ISeries> Series { get; }
        public Axis[] XAxes { get; }
        public Axis[] YAxes { get; }

        public MainWindowViewModel() : this(null) { }

        public MainWindowViewModel(UsbtmcService? usbtmcService = null)
        {
            _usbtmc = usbtmcService;

            _lineSeries = new LineSeries<ObservablePoint>
            {
                Values = new ObservableCollection<ObservablePoint>(),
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

        public void Dispose()
        {
            _offsetDebounceCts?.Cancel();
            _dutyDebounceCts?.Cancel();
            _usbtmc?.Dispose();
        }

        // ─────────────────────────── Свойства ───────────────────────────

        public ObservableCollection<UsbtmcDeviceInfo> Devices { get; } = [];

        [ObservableProperty] private UsbtmcDeviceInfo? _selectedDevice;
        [ObservableProperty] private string _statusText = "Не подключено";
        [ObservableProperty] private string _idnText = "";
        [ObservableProperty] private string _modeText = "";
        [ObservableProperty] private bool _connected;
        [ObservableProperty] private bool _isBusy;
        [ObservableProperty] private double _amplitude = 2.5d;
        [ObservableProperty] private int _periods = 3;
        [ObservableProperty] private int _points = 1000;
        [ObservableProperty] private string _ledContent = "💡 LED Вкл/Выкл";
        [ObservableProperty] private string _connectedContent = "Подключить";

        // ─────────────── Форма сигнала (SIN / SAW / SQR / PWM) ───────────────

        public ObservableCollection<string> Waveforms { get; } =
            ["Синус (SIN)", "Пила (SAW)", "Меандр (SQR)", "ШИМ (PWM)"];

        [ObservableProperty]
        private string _selectedWaveform = "Синус (SIN)";

        [ObservableProperty]
        private bool _isPwm;

        partial void OnSelectedWaveformChanged(string value)
        {
            IsPwm = value == "ШИМ (PWM)";
            _dutyDebounceCts?.Cancel();          
            RefreshDutySliderEnabled();
        }

        partial void OnConnectedChanged(bool value) => RefreshDutySliderEnabled();

        private void RefreshDutySliderEnabled() => DutySliderEnabled = IsPwm && Connected;

        private string WaveformCode => SelectedWaveform switch
        {
            "Пила (SAW)" => "SAW",
            "Меандр (SQR)" => "SQR",
            "ШИМ (PWM)" => "PWM",
            _ => "SIN"
        };

        
        [ObservableProperty]
        private int _duty = 50;

        /// Подпись текущего значения ползунка скважности
        [ObservableProperty]
        private string _dutyText = "50 %";

        /// Ползунок скважности активен только при PWM и подключённом приборе
        [ObservableProperty]
        private bool _dutySliderEnabled;

        /// Каждое движение ползунка перезапускает таймер 100 мс
        partial void OnDutyChanged(int value)
        {
            DutyText = $"{value} %";

            if (_suppressDebounce || !Connected || _usbtmc is null || !IsPwm)
                return;

            _dutyDebounceCts?.Cancel();
            var cts = new CancellationTokenSource();
            _dutyDebounceCts = cts;
            _ = DutyDebounceAsync(cts.Token);
        }

        /// После остановки движения: полная команда :MODE:PWM:A:C:D + график
        private async Task DutyDebounceAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(DebounceMs, token);

                // Не мешаем незавершённому обмену (полудуплекс USBTMC)
                while (IsBusy)
                    await Task.Delay(50, token);

                IsBusy = true;
                try
                {
                    await ApplyModeCoreAsync();
                }
                finally
                {
                    IsBusy = false;
                }
            }
            catch (OperationCanceledException)
            {
                // ползунок двинули снова — предыдущее применение отменено
            }
        }

        // ─────────────── Смещение (ползунок, :OFFS:<V>) ───────────────

        [ObservableProperty]
        private double _offset = 0.0d;

        /// Подпись текущего значения ползунка смещения
        [ObservableProperty]
        private string _offsetText = "0.00 В";

        partial void OnOffsetChanged(double value)
        {
            OffsetText = $"{value.ToString("F2", CultureInfo.InvariantCulture)} В";

            if (_suppressDebounce || !Connected || _usbtmc is null)
                return;

            _offsetDebounceCts?.Cancel();
            var cts = new CancellationTokenSource();
            _offsetDebounceCts = cts;
            _ = OffsetDebounceAsync(value, cts.Token);
        }

        private async Task OffsetDebounceAsync(double offset, CancellationToken token)
        {
            try
            {
                await Task.Delay(DebounceMs, token);

                while (IsBusy)
                    await Task.Delay(50, token);

                IsBusy = true;
                try
                {
                    if (_usbtmc is null) return;
                    StatusText = $"Смещение {Scpi(offset)} В → прибор, обновление графика...";
                    await _usbtmc.WriteAsync($":OFFS:{Scpi(offset)}");
                    await FetchWaveformAsync();
                }
                finally
                {
                    IsBusy = false;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                StatusText = $"❌ OFFSET: {ex.Message}";
            }
        }

        // ─────────────────────────── Подключение ───────────────────────────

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
                    _offsetDebounceCts?.Cancel();
                    _dutyDebounceCts?.Cancel();
                    _usbtmc?.Disconnect();
                    StatusText = "Не подключено";
                    IdnText = "";
                    ModeText = "";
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
                        IdnText = await _usbtmc.QueryAsync("*IDN?");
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

        // ─────────────────────────── Управление ─────────────────────────────

        /// Кнопка «Применить режим»: команда + сразу данные и график
        [RelayCommand]
        private async Task ApplyMode(object? sender)
        {
            if (_usbtmc is null) return;
            try
            {
                IsBusy = true;
                await ApplyModeCoreAsync();
            }
            catch (Exception ex)
            {
                StatusText = $"❌ {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// Общая логика: :MODE:<ТИП>:<АМП>[:<ПЕР>[:<СКВАЖН>]] + :MODE? + :MEAS:N?
        private async Task ApplyModeCoreAsync()
        {
            if (_usbtmc is null) return;

            var code = WaveformCode;

            var modeCmd = code == "PWM"
                ? $":MODE:PWM:{Scpi(Amplitude)}:{Periods}:{Duty}"
                : $":MODE:{code}:{Scpi(Amplitude)}:{Periods}";

            await _usbtmc.WriteAsync(modeCmd);              // команда БЕЗ ответа

            var mode = await _usbtmc.QueryAsync(":MODE?");  // контрольный запрос
            ModeText = $"Режим: {mode}";

            StatusText = code == "PWM"
                ? $"✅ PWM: {Scpi(Amplitude)} В, {Periods} пер., скважность {Duty} % — обновление графика..."
                : $"✅ Режим: {code}, {Scpi(Amplitude)} В, {Periods} пер. — обновление графика...";

            await FetchWaveformAsync();
        }

        /// Запрос :MEAS:<N>? и перестроение графика
        private async Task FetchWaveformAsync()
        {
            if (_usbtmc is null) return;

            var points = Points;
            StatusText = $"Загрузка {points} точек...";

            var data = await _usbtmc.GetWaveformAsync(points);

            UpdateChart(data);

            StatusText = $"✅ Получено {data.Length} точек | " +
                         $"мин={data.Min():F3} макс={data.Max():F3}";
        }

        /// Замена Values целиком → одно уведомление → одна перерисовка
        private void UpdateChart(double[] data)
        {
            _lineSeries.Values = new ObservableCollection<ObservablePoint>(
                data.Select((v, i) => new ObservablePoint(i, v)));

            if (data.Length > 0)
            {
                var min = data.Min();
                var max = data.Max();
                var margin = Math.Max((max - min) * 0.15, 0.5);
                YAxes[0].MinLimit = min - margin;
                YAxes[0].MaxLimit = max + margin;
            }
        }

        [RelayCommand]
        private async Task ToggleLed(object? sender)
        {
            if (_usbtmc is null) return;
            try
            {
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
            if (_usbtmc is null) return;
            try
            {
                _offsetDebounceCts?.Cancel();
                _dutyDebounceCts?.Cancel();

                await _usbtmc.WriteAsync("*RST");
                _ledState = false;
                LedContent = "💡 LED Вкл";

                // Синхронизация UI с дефолтами прибора без запуска дебаунсов
                _suppressDebounce = true;
                SelectedWaveform = "Синус (SIN)";
                Amplitude = 1.0d;
                Periods = 1;
                Duty = 50;
                Offset = 0.0d;
                _suppressDebounce = false;

                ModeText = "Режим: SIN,1.000,1 (сброс)";

                await FetchWaveformAsync();
                StatusText = "✅ Устройство сброшено, график обновлён";
            }
            catch (Exception ex)
            {
                StatusText = $"❌ Reset: {ex.Message}";
            }
        }

        /// Инвариантное форматирование чисел для SCPI (точка, а не запятая)
        private static string Scpi(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
    }
}