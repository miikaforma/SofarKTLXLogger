using System.Collections.Concurrent;
using System.Buffers;
using System.Net.Sockets;
using InfluxDB.LineProtocol.Client;
using InfluxDB.LineProtocol.Payload;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using SofarKTLXLogger.Daytime;
using SofarKTLXLogger.Helpers;
using SofarKTLXLogger.ModbusRTU.ProductInformation;
using SofarKTLXLogger.ModbusRTU.RealtimeData;
using SofarKTLXLogger.Settings;
using SofarKTLXLogger.SolarmanV5;
using SofarKTLXLogger.SolarmanV5.Protocol;

namespace SofarKTLXLogger;

public class Logger
{
    private ILogger<Logger> _logger;
    private readonly ISolarmanV5Client _client;
    private readonly ProductInfoSettings _productInfoSettings;
    private readonly RealTimeDataSettings _realTimeDataSettings;
    private readonly InfluxDbSettings _influxDbSettings;
    private readonly LoggerSettings _loggerSettings;
    private readonly AppSettings _appSettings;
    private readonly IDaytimeService _daytimeService;
    private readonly TimescaleDbSettings _timescaleDbSettings;

    public Logger(ISolarmanV5Client client, IOptions<ProductInfoSettings> productInfoSettings,
        IOptions<RealTimeDataSettings> realTimeDataSettings, IOptions<InfluxDbSettings> influxDbSettings,
        ILogger<Logger> logger, IDaytimeService daytimeService, IOptions<AppSettings> appSettings,
        IOptions<LoggerSettings> loggerSettings, IOptions<TimescaleDbSettings> timescaleDbSettings)
    {
        _client = client;
        _logger = logger;
        _daytimeService = daytimeService;
        _timescaleDbSettings = timescaleDbSettings.Value;
        _loggerSettings = loggerSettings.Value;
        _appSettings = appSettings.Value;
        _productInfoSettings = productInfoSettings.Value;
        _realTimeDataSettings = realTimeDataSettings.Value;
        _influxDbSettings = influxDbSettings.Value;
    }

    public void Run()
    {
        var hwDataResponse =
            ProtocolResponse.FromReadonlySequence(
                new ReadOnlySequence<byte>(_client.GetHwData()));
        var productInformation = new ProductInformation(hwDataResponse.ModbusFrame);
        _logger.LogInformation("{ProductInformation}", productInformation);
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        // await PrintProductInformation(cancellationToken: cancellationToken);
        // await PrintRealTimeInformation(cancellationToken: cancellationToken);

        _logger.LogInformation("Starting Logger");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (await _daytimeService.IsDaytime())
                {
                    // Create a CancellationToken that gets canceled after a timeout period
                    using var cts =
                        cancellationToken.ExtendWithDelayedToken(TimeSpan.FromMilliseconds(_appSettings.Timeout));
                    _ = LogRealTimeInformation(cancellationToken: cts.Token).ConfigureAwait(false);
                }
                else
                {
                    _logger.LogDebug("Skipping logging because it's not daytime");
                }
                
                await Task.Delay(_appSettings.LoggingInterval, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error occurred executing {LogRealTimeInformation}", nameof(LogRealTimeInformation));
                await Task.Delay(_appSettings.LoggingInterval, cancellationToken);
            }
        }
    }

    private async Task PrintProductInformation(CancellationToken cancellationToken = default)
    {
        var modbusFrame = new ReadProductInformation(_productInfoSettings.StartRegister,
            _productInfoSettings.RegisterCount).GetFrameData();
        var response = await _client.SendAsync(modbusFrame, cancellationToken: cancellationToken);
        var productInformation = ProductInformation.FromProtocolResponse(response);

        _logger.LogInformation("{ProductInformation}", productInformation);
    }

    private async Task PrintRealTimeInformation(CancellationToken cancellationToken = default)
    {
        {
            var modbusFrame = new ReadRealtimeData(_realTimeDataSettings.InverterStartRegister,
                _realTimeDataSettings.InverterRegisterCount).GetFrameData();
            var response = await _client.SendAsync(modbusFrame, cancellationToken: cancellationToken);
            var inverterData = InverterData.FromProtocolResponse(response);
            _logger.LogInformation("{InverterData}", inverterData);
        }

        {
            var modbusFrame = new ReadRealtimeData(_realTimeDataSettings.PvStartRegister,
                _realTimeDataSettings.PvRegisterCount).GetFrameData();
            var response = await _client.SendAsync(modbusFrame, cancellationToken: cancellationToken);
            var pvData = InverterData.FromProtocolResponse(response);
            _logger.LogInformation("{PVData}", pvData);
        }
    }

    private async Task LogRealTimeInformation(CancellationToken cancellationToken = default)
    {
        InverterData? inverterData = null;
        PvData? pvData = null;
        var timestamp = DateTime.UtcNow;
        try
        {
            _logger.LogDebug("Logging real time information");
            var modbusFrame = new ReadRealtimeData(_realTimeDataSettings.InverterStartRegister,
                _realTimeDataSettings.InverterRegisterCount).GetFrameData();
            using var cts =
                cancellationToken.ExtendWithDelayedToken(TimeSpan.FromMilliseconds(_loggerSettings.Timeout));
            var response = await _client.SendAsync(modbusFrame, cancellationToken: cts.Token);
            inverterData = InverterData.FromProtocolResponse(response);
            timestamp = DateTime.UtcNow;

            _logger.LogDebug("{DataPreview}", inverterData.DataPreview);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException)
        {
            // If couldn't connect, cancel
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unknown error retrieving real time inverter data. {Response}",
                BitConverter.ToString(_client.ResponseData.ToArray()).Replace("-", ""));
        }

        if (_realTimeDataSettings.PvEnabled)
        {
            try
            {
                var modbusFrame = new ReadRealtimeData(_realTimeDataSettings.PvStartRegister,
                    _realTimeDataSettings.PvRegisterCount).GetFrameData();
                using var cts =
                    cancellationToken.ExtendWithDelayedToken(TimeSpan.FromMilliseconds(_loggerSettings.Timeout));
                var response = await _client.SendAsync(modbusFrame, cancellationToken: cts.Token);
                pvData = PvData.FromProtocolResponse(response);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unknown error retrieving real time pv data. {Response}",
                    BitConverter.ToString(_client.ResponseData.ToArray()).Replace("-", ""));
            }
        }

        // Write results to InfluxDB
        await WriteRealTimeInformationToInfluxDb(inverterData, pvData, timestamp, cancellationToken);
        
        // Write results to TimescaleDB
        await WriteRealTimeInformationToTimescaleDb(inverterData, timestamp, cancellationToken);
    }

    private async Task WriteRealTimeInformationToInfluxDb(InverterData? inverterData, PvData? pvData, DateTime timestamp,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (_influxDbSettings.Enabled && (inverterData != null || pvData != null))
            {
                var metrics = new Dictionary<string, object>();

                inverterData?.AddMetrics(ref metrics);
                pvData?.AddMetrics(ref metrics);

                var pointData = new LineProtocolPoint(
                    _influxDbSettings.MetricName,
                    metrics,
                    null,
                    timestamp);

                var payload = new LineProtocolPayload();
                payload.Add(pointData);

                var client = new LineProtocolClient(new Uri(_influxDbSettings.Address), _influxDbSettings.DbName,
                    _influxDbSettings.Username, _influxDbSettings.Password);
                using var cts =
                    cancellationToken.ExtendWithDelayedToken(TimeSpan.FromMilliseconds(_influxDbSettings.Timeout));
                var influxResult = await client.WriteAsync(payload, cancellationToken);
                if (!influxResult.Success)
                    _logger.LogWarning("Error while saving data to InfluxDB. {ErrorMessage}",
                        influxResult.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unknown error while saving data to InfluxDB");
        }
    }
    
    /// <summary>
    /// Readings whose TimescaleDB write failed, written again with the next reading.
    /// About two days of daytime readings; beyond that the oldest are dropped. Kept in
    /// memory only, so a restart during an outage loses them.
    /// </summary>
    private const int MaxPendingTimescale = 20_000;

    private readonly ConcurrentQueue<(InverterData Data, DateTime Timestamp)> _pendingTimescale = new();
    private readonly SemaphoreSlim _timescaleLock = new(1, 1);
    private bool _timescaleFailing;

    private async Task WriteRealTimeInformationToTimescaleDb(InverterData? inverterData, DateTime timestamp,
        CancellationToken cancellationToken = default)
    {
        if (!_timescaleDbSettings.Enabled || inverterData == null) return;

        _pendingTimescale.Enqueue((inverterData, timestamp));
        var dropped = 0;
        while (_pendingTimescale.Count > MaxPendingTimescale && _pendingTimescale.TryDequeue(out _)) dropped++;
        if (dropped > 0)
            _logger.LogError("Dropped {Count} of the oldest waiting readings: TimescaleDB has been unavailable too long.", dropped);

        // Readings are polled in parallel tasks: one writer at a time keeps the order.
        await _timescaleLock.WaitAsync(cancellationToken);
        try
        {
            var waiting = _pendingTimescale.Count;
            var written = 0;
            while (!cancellationToken.IsCancellationRequested && _pendingTimescale.TryPeek(out var item))
            {
                try
                {
                    await InsertToTimescaleDb(item.Data, item.Timestamp, cancellationToken);
                }
                catch (Exception ex)
                {
                    if (!_timescaleFailing)
                        _logger.LogError(ex, "Error writing to TimescaleDB; keeping the readings and retrying with the next one.");
                    else
                        _logger.LogWarning("Writing to TimescaleDB still fails ({Message}); {Count} readings waiting.",
                            ex.Message, _pendingTimescale.Count);
                    _timescaleFailing = true;
                    return;
                }

                _pendingTimescale.TryDequeue(out _);
                written++;
            }

            if (_timescaleFailing && _pendingTimescale.IsEmpty)
            {
                _timescaleFailing = false;
                _logger.LogInformation("TimescaleDB is available again; wrote {Count} waiting readings.", written);
            }
            else if (waiting > 1 && written > 0)
            {
                _logger.LogDebug("Wrote {Count} readings to TimescaleDB.", written);
            }
        }
        finally
        {
            _timescaleLock.Release();
        }
    }

    private async Task InsertToTimescaleDb(InverterData inverterData, DateTime timestamp, CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(_timescaleDbSettings.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = new NpgsqlCommand($@"INSERT INTO {_timescaleDbSettings.TableName} 
(time, plant_id, device_id, operating_state, fault1, fault2, fault3, fault4, fault5, 
 solar_voltage_pv1, solar_current_pv1, solar_voltage_pv2, solar_current_pv2, 
 solar_power_pv1, solar_power_pv2, output_power_active, output_power_reactive, 
 grid_freq_frequency, output_voltage_l1, output_current_l1, output_voltage_l2, 
 output_current_l2, output_voltage_l3, output_current_l3, solar_production_total, 
 solar_time_total, solar_production_today, solar_time_today, inverter_temp_module, 
 inverter_temp_inner, inverter_voltage_bus, inverter_voltage_pv1_voltage_sample, 
 inverter_current_pv1_current_sample, inverter_countdown_time, inverter_alert_message, 
 input_mode, communication_board_inner_message, inverter_insulation_pv1, inverter_insulation_pv2, 
 cathode_insulation_impedance, country_code) 
VALUES (@time, @plant_id, @device_id, @OperatingState, @Fault1, @Fault2, @Fault3, @Fault4, @Fault5, 
        @SolarVoltage_PV1, @SolarCurrent_PV1, @SolarVoltage_PV2, @SolarCurrent_PV2, 
        @SolarPower_PV1, @SolarPower_PV2, @OutputPower_Active, @OutputPower_Reactive, 
        @OutputFreq_Frequency, @OutputVoltage_L1, @OutputCurrent_L1, @OutputVoltage_L2, 
        @OutputCurrent_L2, @OutputVoltage_L3, @OutputCurrent_L3, @SolarProduction_Total, 
        @SolarTime_Total, @SolarProduction_Today, @SolarTime_Today, @InverterTemp_Module, 
        @InverterTemp_Inner, @InverterVoltage_Bus, @InverterVoltage_PV1VoltageSample, @InverterCurrent_PV1CurrentSample, @InverterCountdown_Time, @InverterAlertMessage, 
        @InputMode, @CommunicationBoardInnerMessage, @InverterInsulation_PV1, @InverterInsulation_PV2, 
        @InverterInsulation_PV, @CountryCode)
ON CONFLICT (time, plant_id, device_id) DO NOTHING", conn);
        cmd.Parameters.AddWithValue("time", timestamp);
        cmd.Parameters.AddWithValue("plant_id", _timescaleDbSettings.PlantId);
        cmd.Parameters.AddWithValue("device_id", _timescaleDbSettings.DeviceId);
        
        inverterData.AddMetrics(cmd.Parameters);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
