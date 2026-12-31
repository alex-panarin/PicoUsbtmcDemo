using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.Painting.Effects;
using PicoUsbtmcDemo.Services;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using usbtmclib;

namespace PicoUsbtmcDemo.ViewModels
{
    public partial class MainWindowViewModel : ViewModelBase, IDisposable
    {
        private const int DebounceMs = 200;
        private const int ErrQueueDepth = 8;
        private const int TempPollMs = 400;
        private const double TempWindowSeconds = 60;
        private const double TempYMarginFactor = 0.2;
        private const double TempYMinMargin = 0.5;
        private const double ChartYMarginFactor = 0.15;
        private const double ChartYMinMargin = 0.5;

        private readonly UsbtmcService? _usbtmc;
        private bool _ledState;
        private readonly LineSeries<ObservablePoint> _lineSeries;
        private readonly LineSeries<ObservablePoint> _tempLineSeries;
        private readonly ObservableCollection<ObservablePoint> _tempPoints = [];
        private CancellationTokenSource? _offsetDebounceCts;
        private CancellationTokenSource? _dutyDebounceCts;
        private CancellationTokenSource? _tempPollCts;
        private PeriodicTimer? _tempPollTimer;
        private bool _suppressDebounce;

        public ObservableCollection<ISeries> Series { get; }
        public Axis[] XAxes { get; }
        public Axis[] YAxes { get; }
        public ObservableCollection<ISeries> TempSeries { get; }
        public Axis[] TempXAxes { get; }
        public Axis[] TempYAxes { get; }

        public MainWindowViewModel() : this(null) { }

        public MainWindowViewModel(UsbtmcService? usbtmcService = null)
        {
            _usbtmc = usbtmcService;

            var dark = LoadDarkTheme();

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
                    LabelsPaint = LabelPaint(dark),
                    NamePaint = AxisNamePaint(dark),
                    SeparatorsPaint = CreateGridPaint(dark)
                }
            ];
            YAxes =
            [
                new Axis
                {
                    Name = "U (В)",
                    MinLimit = -6,
                    MaxLimit = 6,
                    LabelsPaint = LabelPaint(dark),
                    NamePaint = AxisNamePaint(dark),
                    SeparatorsPaint = CreateGridPaint(dark)
                }
            ];

            _tempLineSeries = new LineSeries<ObservablePoint>
            {
                Values = _tempPoints,
                Stroke = new SolidColorPaint(SKColors.OrangeRed) { StrokeThickness = 2 },
                GeometryStroke = null,
                GeometryFill = null,
                Fill = null,
                Name = "Температура"
            };
            TempSeries = [_tempLineSeries];

            TempXAxes =
            [
                new Axis
                {
                    Name = "t, с",
                    MinStep = 5,
                    MinLimit = 0,
                    MaxLimit = TempWindowSeconds,
                    LabelsPaint = LabelPaint(dark),
                    NamePaint = AxisNamePaint(dark),
                    SeparatorsPaint = CreateGridPaint(dark)
                }
            ];
            TempYAxes =
            [
                new Axis
                {
                    Name = "T, °C",
                    LabelsPaint = LabelPaint(dark),
                    NamePaint = AxisNamePaint(dark),
                    SeparatorsPaint = CreateGridPaint(dark)
                }
            ];

            ApplyTheme(dark, save: false);
        }

        public void Dispose()
        {
            StopTempPolling();
            _offsetDebounceCts?.Cancel();
            _offsetDebounceCts?.Dispose();
            _dutyDebounceCts?.Cancel();
            _dutyDebounceCts?.Dispose();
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
        [ObservableProperty] private bool _isPwm = false;

        // НОВОЕ: тема
        [ObservableProperty] private bool _isDarkTheme;
        [ObservableProperty] private string _themeButtonContent = "🌙 Тёмная тема";

        // TEMP
        [ObservableProperty] private bool _tempPolling;
        [ObservableProperty] private string _tempButtonContent = "▶ Опрос температуры";
        [ObservableProperty] private string _lastTempText = "—";
        [ObservableProperty] private string _tempStatusText = "TEMP: остановлено";

        // ─────────────────────────── НОВОЕ: темы ───────────────────────────

        [RelayCommand]
        private void ToggleTheme(object? sender) => ApplyTheme(!IsDarkTheme);

        private void ApplyTheme(bool dark, bool save = true)
        {
            IsDarkTheme = dark;
            ThemeButtonContent = dark ? "☀️ Светлая тема" : "🌙 Тёмная тема";

            // Панели, кнопки, тексты переключатся сами (DynamicResource в XAML)
            if (Application.Current is { } app)
                app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

            // Skia-краски чартов в тему Avalonia не входят — перекрашиваем вручную
            XAxes[0].LabelsPaint = LabelPaint(dark);
            XAxes[0].NamePaint = AxisNamePaint(dark);
            XAxes[0].SeparatorsPaint = CreateGridPaint(dark);
            YAxes[0].LabelsPaint = LabelPaint(dark);
            YAxes[0].NamePaint = AxisNamePaint(dark);
            YAxes[0].SeparatorsPaint = CreateGridPaint(dark);
            TempXAxes[0].LabelsPaint = LabelPaint(dark);
            TempXAxes[0].NamePaint = AxisNamePaint(dark);
            TempXAxes[0].SeparatorsPaint = CreateGridPaint(dark);
            TempYAxes[0].LabelsPaint = LabelPaint(dark);
            TempYAxes[0].NamePaint = AxisNamePaint(dark);
            TempYAxes[0].SeparatorsPaint = CreateGridPaint(dark);

            if (save) SaveDarkTheme(dark);
        }

        private static SolidColorPaint LabelPaint(bool dark) =>
            new SolidColorPaint(dark ? SKColors.LightGray : SKColors.Gray);

        private static SolidColorPaint AxisNamePaint(bool dark) =>
            new SolidColorPaint(dark ? SKColors.WhiteSmoke : SKColors.DarkSlateGray);

        private static SolidColorPaint CreateGridPaint(bool dark) =>
            new SolidColorPaint(dark ? SKColors.DimGray : SKColors.Gray)
            {
                StrokeThickness = 0.5f,
                PathEffect = new DashEffect([ 3, 3 ])
            };

        // ── Хранение выбора темы ──
        private static string ThemeFilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                         "PicoUsbtmcDemo", "theme.dark");

        private static bool LoadDarkTheme()
        {
            try { return File.Exists(ThemeFilePath); }
            catch { return false; }
        }

        private static void SaveDarkTheme(bool dark)
        {
            try
            {
                var dir = Path.GetDirectoryName(ThemeFilePath);
                if (dir != null)
                {
                    Directory.CreateDirectory(dir);
                    if (dark) File.WriteAllText(ThemeFilePath, "dark");
                    else if (File.Exists(ThemeFilePath)) File.Delete(ThemeFilePath);
                }
            }
            catch { /* настройки не критичны */ }
        }

        // ─────────── Форма сигнала: SIN / RAMP / SQU / PWM ───────────

        public ObservableCollection<string> Waveforms { get; } =
            ["Синус (SIN)", "Пила (RAMP)", "Меандр (SQU)", "ШИМ (PWM)"];

        [ObservableProperty]
        private string _selectedWaveform = "Синус (SIN)";

        private string WaveformCode => SelectedWaveform switch
        {
            "Пила (RAMP)" => "RAMP",
            "Меандр (SQU)" => "SQU",
            "ШИМ (PWM)" => "PWM",
            _ => "SIN"
        };

        // ─────────── Скважность (ползунок, :SOUR:FUNC:DCYC) ───────────

        [ObservableProperty] private int _duty = 50;
        [ObservableProperty] private string _dutyText = "50 %";

        partial void OnDutyChanged(int value)
        {
            DutyText = $"{value} %";
            if (_suppressDebounce || !Connected || _usbtmc is null) return;

            _dutyDebounceCts?.Cancel();
            var cts = new CancellationTokenSource();
            _dutyDebounceCts = cts;
            _ = DutyDebounceAsync(cts.Token);
        }

        private async Task DutyDebounceAsync(CancellationToken token)
        {
            async Task Action(CancellationToken ct)
            {
                if (_usbtmc is null) return;
                StatusText = $"Скважность {Duty} % → прибор, обновление графика...";
                await _usbtmc.WriteAsync($":SOUR:FUNC:DCYC {Duty}");

                var err = await DrainErrorsAsync();
                if (err is not null) { StatusText = $"❌ SCPI: {err}"; return; }

                ModeText = $"Режим: {LocalModeString()}";
                await FetchWaveformAsync();
            }
            await DebounceAsync(Action, token);
        }

        // ─────────── Смещение (ползунок, :SOUR:VOLT:OFFS) ───────────

        [ObservableProperty] private double _offset = 0.0d;
        [ObservableProperty] private string _offsetText = "0.00 В";

        partial void OnOffsetChanged(double value)
        {
            OffsetText = $"{value.ToString("F2", CultureInfo.InvariantCulture)} В";
            if (_suppressDebounce || !Connected || _usbtmc is null) return;

            _offsetDebounceCts?.Cancel();
            var cts = new CancellationTokenSource();
            _offsetDebounceCts = cts;
            _ = OffsetDebounceAsync(value, cts.Token);
        }

        private async Task DebounceAsync(Func<CancellationToken, Task> action, CancellationToken token)
        {
            try
            {
                await Task.Delay(DebounceMs, token);
                while (IsBusy) await Task.Delay(50, token);

                IsBusy = true;
                try
                {
                    await action(token);
                }
                finally { IsBusy = false; }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                StatusText = $"❌ Ошибка: {ex.Message}";
            }
        }

        private async Task OffsetDebounceAsync(double offset, CancellationToken token)
        {
            async Task Action(CancellationToken ct)
            {
                if (_usbtmc is null) return;
                StatusText = $"Смещение {Scpi(offset)} В → прибор, обновление графика...";
                await _usbtmc.WriteAsync($":SOUR:VOLT:OFFS {Scpi(offset)}");

                var err = await DrainErrorsAsync();
                if (err is not null) { StatusText = $"❌ SCPI: {err}"; return; }

                ModeText = $"Режим: {LocalModeString()}";
                await FetchWaveformAsync();
            }
            await DebounceAsync(Action, token);
        }

        // ─────────── TEMP: опрос :SOUR:TEMP? каждые 400 мс ───────────

        [RelayCommand]
        private Task ToggleTemp()
        {
            if (TempPolling) StopTempPolling();
            else StartTempPolling();
            return Task.CompletedTask;
        }

        private void StartTempPolling()
        {
            if (_usbtmc is null || !Connected) return;

            _tempPoints.Clear();
            TempXAxes[0].MinLimit = 0;
            TempXAxes[0].MaxLimit = TempWindowSeconds;
            TempYAxes[0].MinLimit = null;
            TempYAxes[0].MaxLimit = null;

            TempPolling = true;
            TempButtonContent = "⏹ Остановить опрос";
            TempStatusText = $"TEMP: опрос каждые {TempPollMs} мс...";

            _tempPollCts?.Cancel();
            _tempPollCts?.Dispose();
            var cts = new CancellationTokenSource();
            _tempPollCts = cts;
            _tempPollTimer?.Dispose();
            _tempPollTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(TempPollMs));
            _ = Task.Run(() => TempPollLoopAsync(cts.Token));
        }

        private void StopTempPolling()
        {
            _tempPollCts?.Cancel();
            _tempPollTimer?.Dispose();
            _tempPollTimer = null;
            TempPolling = false;
            TempButtonContent = "▶ Опрос температуры";
            TempStatusText = "TEMP: остановлено";
        }

        private async Task TempPollLoopAsync(CancellationToken token)
        {
            using var timer = _tempPollTimer ?? throw new InvalidOperationException("Timer not initialized");
            var sw = Stopwatch.StartNew();

            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (_usbtmc is null || !TempPolling) break;
                    if (IsBusy) continue;   // полудуплекс: не мешаем основному обмену

                    try
                    {
                        var resp = await _usbtmc.QueryAsync(":SYST:TEMP?");
                        if (!double.TryParse(resp.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var temp))
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                                TempStatusText = $"TEMP: ошибка парсинга: {resp}");
                            continue;
                        }
                        var x = sw.Elapsed.TotalSeconds;
                        await Dispatcher.UIThread.InvokeAsync(() => AppendTempPoint(x, temp));
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                            TempStatusText = $"TEMP: ошибка запроса: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                    TempStatusText = $"TEMP: критическая ошибка: {ex.Message}");
            }
            finally
            {
                _tempPollTimer?.Dispose();
                _tempPollTimer = null;
            }
        }

        private void AppendTempPoint(double xSec, double temp)
        {
            _tempPoints.Add(new ObservablePoint(xSec, temp));
            while (_tempPoints.Count > 0 && (_tempPoints[0].X ?? 0) < xSec - TempWindowSeconds)
                _tempPoints.RemoveAt(0);

            TempXAxes[0].MinLimit = Math.Max(0, xSec - TempWindowSeconds);
            TempXAxes[0].MaxLimit = Math.Max(TempWindowSeconds, xSec);

            if (_tempPoints.Count > 1)
            {
                double min = double.MaxValue, max = double.MinValue;
                foreach (var p in _tempPoints)
                {
                    var y = p.Y ?? 0d;
                    if (y < min) min = y;
                    if (y > max) max = y;
                }
                var margin = Math.Max((max - min) * TempYMarginFactor, TempYMinMargin);
                TempYAxes[0].MinLimit = min - margin;
                TempYAxes[0].MaxLimit = max + margin;
            }

            LastTempText = $"{temp:F2} °C";
            TempStatusText = $"TEMP: {_tempPoints.Count} точек, шаг {TempPollMs} мс";
        }

        // ─────────────────────────── Подключение ───────────────────────────

        [RelayCommand]
        private async Task RefreshDevices()
        {
            Devices.Clear();
            var devices = await Task.Run(() => _usbtmc?.ListDevices() ?? []);
            foreach (var d in devices) Devices.Add(d);
            if (devices.Count > 0) SelectedDevice = Devices[0];
            StatusText = devices.Count > 0
                ? $"Найдено устройств: {devices.Count}"
                : "Устройства не найдены";
        }

        [RelayCommand]
        private async Task Connect()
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
                    StopTempPolling();
                    _offsetDebounceCts?.Cancel();
                    _dutyDebounceCts?.Cancel();
                    _usbtmc?.Disconnect();
                    StatusText = "Не подключено";
                    IdnText = "";
                    ModeText = "";
                    Connected = false;
                    Devices.Clear();
                    SelectedDevice = null;
                    IsPwm = false;
                }
                else
                {
                    StatusText = "Подключение...";
                    if (_usbtmc is not null)
                    {
                        await _usbtmc.ConnectAsync(info);
                        IdnText = await _usbtmc.QueryAsync("*IDN?");
                        Connected = true;
                        await SyncUiFromDeviceAsync();
                        StatusText = "✅ Подключено";
                        await FetchWaveformAsync();
                    }
                }
            }
            catch (Exception ex) { StatusText = $"❌ Ошибка: {ex.Message}"; }
            finally { ConnectedContent = Connected ? "Отключить" : "Подключить"; }
        }

        private async Task SyncUiFromDeviceAsync()
        {
            if (_usbtmc is null) return;

            var shap = (await _usbtmc.QueryAsync(":SOUR:FUNC:SHAP?")).Trim();
            var ampl = (await _usbtmc.QueryAsync(":SOUR:VOLT:AMPL?")).Trim();
            var per = (await _usbtmc.QueryAsync(":SOUR:PER?")).Trim();
            var dcyc = (await _usbtmc.QueryAsync(":SOUR:FUNC:DCYC?")).Trim();
            var offs = (await _usbtmc.QueryAsync(":SOUR:VOLT:OFFS?")).Trim();
            var led = (await _usbtmc.QueryAsync(":SYST:LED?")).Trim();

            _suppressDebounce = true;
            SelectedWaveform = shap switch
            {
                "RAMP" => "Пила (RAMP)",
                "SQU" => "Меандр (SQU)",
                "PWM" => "ШИМ (PWM)",
                _ => "Синус (SIN)"
            };
            if (!double.TryParse(ampl, NumberStyles.Float, CultureInfo.InvariantCulture, out var amplValue)) amplValue = 1.0;
            Amplitude = amplValue;
            if (!int.TryParse(per, out var perValue)) perValue = 1;
            Periods = perValue;
            if (!double.TryParse(dcyc, NumberStyles.Float, CultureInfo.InvariantCulture, out var dcycValue)) dcycValue = 50;
            Duty = (int)Math.Round(dcycValue);
            if (!double.TryParse(offs, NumberStyles.Float, CultureInfo.InvariantCulture, out var offsValue)) offsValue = 0.0;
            Offset = offsValue;
            IsPwm = shap == "PWM";
            _suppressDebounce = false;

            _ledState = led == "1";
            LedContent = _ledState ? "💡 LED Выкл" : "💡 LED Вкл";
            ModeText = $"Режим: {LocalModeString()}";
        }

        // ─────────────────────────── Управление ─────────────────────────────

        [RelayCommand]
        private async Task ApplyMode(object? sender)
        {
            if (_usbtmc is null || !Connected) return;
            try
            {
                IsBusy = true;
                await ApplyModeCoreAsync();
            }
            catch (Exception ex) { StatusText = $"❌ {ex.Message}"; }
            finally { IsBusy = false; }
        }

        private async Task ApplyModeCoreAsync()
        {
            if (_usbtmc is null) return;

            await _usbtmc.WriteAsync($":SOUR:FUNC:SHAP {WaveformCode}");
            await _usbtmc.WriteAsync($":SOUR:VOLT:AMPL {Scpi(Amplitude)}");
            await _usbtmc.WriteAsync($":SOUR:PER {Periods}");
            await _usbtmc.WriteAsync($":SOUR:FUNC:DCYC {Duty}");
            await _usbtmc.WriteAsync($":SOUR:VOLT:OFFS {Scpi(Offset)}");

            var err = await DrainErrorsAsync();
            if (err is not null) { StatusText = $"❌ SCPI: {err}"; return; }

            IsPwm = WaveformCode == "PWM";
            ModeText = $"Режим: {LocalModeString()}";
            StatusText = $"✅ Режим применён: {WaveformCode} — обновление графика...";
            await FetchWaveformAsync();
        }

        private async Task FetchWaveformAsync()
        {
            if (_usbtmc is null) return;

            if (Points < Periods)
            {
                StatusText = $"⚠ N ({Points}) должно быть ≥ C ({Periods}) — :MEAS? отклонена (-222)";
                return;
            }

            StatusText = $"Загрузка {Points} точек...";
            var data = await _usbtmc.GetWaveformAsync(Points);
            UpdateChart(data);
            StatusText = $"✅ Получено {data.Length} точек | мин={data.Min():F3} макс={data.Max():F3}";
        }

        private void UpdateChart(double[] data)
        {
            _lineSeries.Values = new ObservableCollection<ObservablePoint>(
                data.Select((v, i) => new ObservablePoint(i, v)));

            if (data.Length > 0)
            {
                var min = data.Min();
                var max = data.Max();
                var margin = Math.Max((max - min) * ChartYMarginFactor, ChartYMinMargin);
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
                await _usbtmc.WriteAsync(_ledState ? ":SYST:LED ON" : ":SYST:LED OFF");
                var resp = (await _usbtmc.QueryAsync(":SYST:LED?")).Trim();
                _ledState = resp == "1";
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

                _suppressDebounce = true;
                SelectedWaveform = "Синус (SIN)";
                Amplitude = 1.0d;
                Periods = 1;
                Duty = 50;
                Offset = 0.0d;
                _suppressDebounce = false;

                ModeText = $"Режим: {LocalModeString()}";
                await FetchWaveformAsync();
                StatusText = "✅ Устройство сброшено, график обновлён";
            }
            catch (Exception ex) { StatusText = $"❌ Reset: {ex.Message}"; }
        }

        // ─────────────────────────── Очередь ошибок ───────────────────────────

        private async Task<string?> DrainErrorsAsync()
        {
            if (_usbtmc is null) return null;

            var errors = new List<string>();
            for (int i = 0; i <= ErrQueueDepth; i++)
            {
                var resp = (await _usbtmc.QueryAsync(":SYST:ERR?")).Trim();
                if (resp.Split(',')[0].Trim() == "0") break;
                errors.Add(resp);
            }
            return errors.Count > 0 ? string.Join(" | ", errors) : null;
        }

        private string LocalModeString() =>
            $"{WaveformCode}, A={Scpi(Amplitude)} V, C={Periods}, D={Duty} %, O={Scpi(Offset)} V";

        private static string Scpi(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
    }
}