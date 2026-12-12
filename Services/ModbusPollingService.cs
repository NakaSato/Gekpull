using System;
using System.IO;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using Gekpull.Models;
using NModbus;
using NModbus.Serial;

namespace Gekpull.Services;

/// <summary>
/// Polls a Modbus RTU slave in a background loop (Task.Run + PeriodicTimer),
/// so serial I/O never blocks the UI thread.
/// Events are raised on the background thread: subscribers must marshal to the UI
/// themselves (Dispatcher.UIThread.Post).
/// </summary>
public sealed class ModbusPollingService : IAsyncDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>Raised by Start(), on the caller's (UI) thread, before the first read.</summary>
    public event EventHandler<PollSettings>? Started;

    /// <summary>Raised after each successful read. Raised on a background thread.</summary>
    public event EventHandler<PollResult>? DataReceived;

    /// <summary>Raised when a read fails (timeout, CRC, slave exception). Polling continues.</summary>
    public event EventHandler<Exception>? PollFailed;

    /// <summary>Raw Tx/Rx frames and connection messages. Raised on the background thread.</summary>
    public event EventHandler<TrafficEntry>? Traffic;

    /// <summary>Raised once when the loop ends: stopped, or a fatal error such as the port failing to open.</summary>
    public event EventHandler<Exception?>? Stopped;

    public bool IsRunning => _loop is { IsCompleted: false };

    public void Start(PollSettings settings)
    {
        if (IsRunning)
            throw new InvalidOperationException("Polling is already running.");

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        Started?.Invoke(this, settings);
        _loop = Task.Run(() => RunAsync(settings, token), token);
    }

    public async Task StopAsync()
    {
        if (_cts is null || _loop is null)
            return;

        _cts.Cancel();
        try
        {
            // NModbus reads take no CancellationToken, so stopping can wait
            // for up to one TimeoutMs while an in-flight read finishes.
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _loop = null;
        }
    }

    private async Task RunAsync(PollSettings s, CancellationToken ct)
    {
        Exception? fatal = null;
        try
        {
            using var port = new SerialPort(s.PortName, s.BaudRate, s.Parity, s.DataBits, s.StopBits);
            port.Open();
            Log(TrafficKind.Info, $"Opened {s.PortName} {s.BaudRate} {s.DataBits}{s.Parity.ToString()[0]}{(int)s.StopBits}, slave {s.SlaveId}, FC03 @{s.StartAddress} x{s.Count}");

            var stream = new TrafficStreamResource(new SerialPortAdapter(port), e => Traffic?.Invoke(this, e));
            var factory = new ModbusFactory();
            using IModbusSerialMaster master = factory.CreateRtuMaster(stream);
            master.Transport.ReadTimeout = s.TimeoutMs;
            master.Transport.WriteTimeout = s.TimeoutMs;
            master.Transport.Retries = 0; // the next tick is the retry

            using var timer = new PeriodicTimer(s.Interval);
            do
            {
                try
                {
                    ushort[] values = await master
                        .ReadHoldingRegistersAsync(s.SlaveId, s.StartAddress, s.Count)
                        .ConfigureAwait(false);

                    DataReceived?.Invoke(this, new PollResult(DateTime.Now, s.StartAddress, values));
                }
                catch (Exception ex) when (ex is TimeoutException or IOException or SlaveException or InvalidOperationException)
                {
                    stream.Flush(); // log partial/garbled responses before the error line
                    Log(TrafficKind.Error, ex is TimeoutException ? "Timeout: no (complete) response" : ex.Message);
                    PollFailed?.Invoke(this, ex);
                }
                stream.Flush();
            }
            // If a read takes longer than Interval, PeriodicTimer skips the missed ticks instead of piling them up.
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            fatal = ex; // e.g. port missing or already in use
            Log(TrafficKind.Error, ex.Message);
        }
        finally
        {
            Log(TrafficKind.Info, "Stopped");
            Stopped?.Invoke(this, fatal);
        }
    }

    private void Log(TrafficKind kind, string message) =>
        Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, kind, Message: message));

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
