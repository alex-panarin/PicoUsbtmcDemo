using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using usbtmclib;

namespace PicoUsbtmcDemo.Services;

public class UsbtmcService : IDisposable
{
    private UsbtmcDevice? _device;
    private readonly object _lock = new();

    public bool IsConnected => _device != null;

    /// <summary>
    /// Возвращает список доступных USBTMC устройств.
    /// На Linux: /dev/usbtmcN, на Windows: WinUSB-совместимые устройства.
    /// </summary>
    public IReadOnlyList<UsbtmcDeviceInfo> ListDevices()
    {
        try
        {
            // UsbtmcLib предоставляет статический метод перечисления
            return UsbtmcFinder.Enumerate();
        }
        catch
        {
            return [];
        }
    }

    public async Task ConnectAsync(UsbtmcDeviceInfo info)
    {
        await Task.Run(() =>
        {
            lock (_lock)
            {
                _device?.Dispose();
                _device = UsbtmcFinder.GetDevice(info);
            }
        });
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            _device?.Dispose();
            _device = null;
        }
    }

    /// <summary>
    /// Отправка команды БЕЗ ответа (*RST, SWITCH LED ON, :MODE:...)
    /// </summary>
    public async Task WriteAsync(string command)
    {
        await Task.Run(() =>
        {
            lock (_lock)
            {
                if (_device == null) throw new InvalidOperationException("Устройство не подключено");
                _device.Write(command);
            }
        });
    }

    /// <summary>
    /// Отправка запроса С ответом (*IDN?, :MODE?, :MEAS:N?)
    /// </summary>
    public async Task<string> QueryAsync(string command)
    {
        return await Task.Run(() =>
        {
            lock (_lock)
            {
                if (_device == null) throw new InvalidOperationException("Устройство не подключено");
                return _device.Query(command);
            }
        });
    }

    /// <summary>
    /// Получение массива точек осциллографа
    /// </summary>
    public async Task<double[]> GetWaveformAsync(int points)
    {
        var response = await QueryAsync($":MEAS? {points}");
        return ParseWaveform(response);
    }

    private static double[] ParseWaveform(string csvData)
    {
        if (string.IsNullOrWhiteSpace(csvData))
            return Array.Empty<double>();

        return csvData
            .Trim()
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => double.Parse(s.Trim(), CultureInfo.InvariantCulture))
            .ToArray();
    }

    public void Dispose()
    {
        Disconnect();
        GC.SuppressFinalize(this);
    }
}