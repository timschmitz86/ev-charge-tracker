using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CarCharge.Api.Interfaces;
using CarCharge.Api.Models;
using MQTTnet;
using MQTTnet.Protocol;

namespace CarCharge.Api.Services;

public sealed class MqttHostedService : BackgroundService, IChargingEventPublisher
{
    private readonly MqttOptions _options;
    private readonly ILogger<MqttHostedService> _logger;
    private readonly IServiceProvider _services;
    private readonly Channel<MqttPublication> _publications = Channel.CreateBounded<MqttPublication>(
        new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly MqttClientFactory _mqttFactory = new();
    private IMqttClient? _mqttClient;

    public MqttHostedService(
        Microsoft.Extensions.Options.IOptions<MqttOptions> options,
        ILogger<MqttHostedService> logger,
        IServiceProvider services)
    {
        _options = options.Value;
        _logger = logger;
        _services = services;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("MQTT integration is disabled");
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(_options.Host))
        {
            _logger.LogWarning("MQTT is enabled but no broker host is configured");
            return Task.CompletedTask;
        }

        if (_options.Port is < 1 or > 65535)
        {
            _logger.LogWarning("MQTT is enabled but broker port {Port} is invalid", _options.Port);
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(_options.TopicPrefix))
        {
            _logger.LogWarning("MQTT is enabled but topic prefix is empty");
            return Task.CompletedTask;
        }

        if (_options.KeepaliveSeconds is < 1 or > 65535)
        {
            _logger.LogWarning("MQTT keepalive {KeepaliveSeconds} is invalid", _options.KeepaliveSeconds);
            return Task.CompletedTask;
        }

        if (_options.QoS is < 0 or > 2)
        {
            _logger.LogWarning("MQTT QoS {QoS} is invalid; QoS 0 will be used", _options.QoS);
            _options.QoS = 0;
        }

        return base.StartAsync(cancellationToken);
    }

    public void ChargingStarted(ActiveSession session)
    {
        var payload = new
        {
            timestamp = session.CreatedAt.ToUniversalTime().ToString("O"),
            meter_kwh = session.MeterStart,
            car_km = session.KmStand,
            cost_per_kwh = session.KwCostAtStart
        };

        Publish("event/charging_started", JsonSerializer.Serialize(payload));
        Publish("state/meter_kwh", session.MeterStart.ToString(CultureInfo.InvariantCulture));
        Publish("state/car_km", session.KmStand.ToString(CultureInfo.InvariantCulture));
        Publish("state/cost_per_kwh", session.KwCostAtStart.ToString(CultureInfo.InvariantCulture));
        Publish("state/charging_active", "true");
    }

    public void ChargingFinished(ChargingEntry entry)
    {
        var costPerKwh = entry.KwCostAtTime ?? 0m;
        var payload = new
        {
            timestamp = entry.FinishedAt.ToUniversalTime().ToString("O"),
            meter_kwh = entry.MeterEnd,
            charged_kwh = entry.ChargedKwh,
            car_km = entry.KmStand,
            cost = entry.ChargedKwh * costPerKwh,
            cost_per_kwh = costPerKwh
        };

        Publish("event/charging_finished", JsonSerializer.Serialize(payload));
        Publish("state/meter_kwh", entry.MeterEnd.ToString(CultureInfo.InvariantCulture));
        Publish("state/car_km", entry.KmStand.ToString(CultureInfo.InvariantCulture));
        Publish("state/charged_kwh", entry.ChargedKwh.ToString(CultureInfo.InvariantCulture));
        Publish("state/charging_cost", (entry.ChargedKwh * costPerKwh).ToString(CultureInfo.InvariantCulture));
        Publish("state/cost_per_kwh", costPerKwh.ToString(CultureInfo.InvariantCulture));
        Publish("state/charging_active", "false");
    }

    public void CostChanged(decimal costPerKwh)
    {
        Publish("config/cost_per_kwh/state", costPerKwh.ToString(CultureInfo.InvariantCulture));
        Publish("state/cost_per_kwh", costPerKwh.ToString(CultureInfo.InvariantCulture));
    }

    private void Publish(string topicSuffix, string payload)
    {
        if (!_options.Enabled)
        {
            return;
        }

        _publications.Writer.TryWrite(new MqttPublication(
            $"{_options.TopicPrefix.Trim('/')}/{topicSuffix}",
            payload));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        _mqttClient = _mqttFactory.CreateMqttClient();
        _mqttClient.ApplicationMessageReceivedAsync += HandleApplicationMessageAsync;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var optionsBuilder = _mqttFactory.CreateClientOptionsBuilder()
                    .WithTcpServer(_options.Host, _options.Port)
                    .WithClientId(_options.ClientId)
                    .WithKeepAlivePeriod(TimeSpan.FromSeconds(_options.KeepaliveSeconds))
                    .WithCleanStart();

                if (!string.IsNullOrEmpty(_options.Username))
                {
                    optionsBuilder = optionsBuilder.WithCredentials(
                        _options.Username,
                        _options.Password ?? string.Empty);
                }

                if (_options.UseTls)
                {
                    optionsBuilder = optionsBuilder.WithTlsOptions(tls =>
                    {
                        tls.WithSslProtocols(System.Security.Authentication.SslProtocols.Tls12 |
                                             System.Security.Authentication.SslProtocols.Tls13);
                    });
                }

                var result = await _mqttClient.ConnectAsync(optionsBuilder.Build(), stoppingToken);
                if (result.ResultCode != MqttClientConnectResultCode.Success)
                {
                    throw new InvalidOperationException($"MQTT connection rejected: {result.ResultCode}");
                }

                var subscribeOptions = _mqttFactory.CreateSubscribeOptionsBuilder()
                    .WithTopicFilter(filter => filter
                        .WithTopic($"{_options.TopicPrefix.Trim('/')}/config/cost_per_kwh/set")
                        .WithQualityOfServiceLevel(GetQoS()))
                    .Build();
                await _mqttClient.SubscribeAsync(subscribeOptions, stoppingToken);

                await PublishDiscoveryAsync(stoppingToken);
                CostChanged(_services.GetRequiredService<ChargingService>().GetKwCost());
                _logger.LogInformation("Connected to MQTT broker {Host}:{Port}", _options.Host, _options.Port);

                while (_mqttClient.IsConnected && !stoppingToken.IsCancellationRequested)
                {
                    if (_publications.Reader.TryRead(out var publication))
                    {
                        await PublishAsync(publication, stoppingToken);
                    }
                    else
                    {
                        await Task.Delay(100, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MQTT unavailable; charging tracking remains operational");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_mqttClient is not null)
        {
            try
            {
                await _mqttClient.DisconnectAsync(cancellationToken: cancellationToken);
            }
            catch (Exception)
            {
            }
            _mqttClient.Dispose();
        }

        await base.StopAsync(cancellationToken);
    }

    private async Task PublishAsync(MqttPublication publication, CancellationToken cancellationToken)
    {
        if (_mqttClient is null || !_mqttClient.IsConnected)
        {
            return;
        }

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(publication.Topic)
            .WithPayload(Encoding.UTF8.GetBytes(publication.Payload))
            .WithQualityOfServiceLevel(GetQoS())
            .WithRetainFlag(_options.Retain)
            .Build();

        await _mqttClient.PublishAsync(message, cancellationToken);
    }

    private async Task PublishDiscoveryAsync(CancellationToken cancellationToken)
    {
        var node = SanitizeNodeName(_options.ClientId);
        var device = new
        {
            identifiers = new[] { node },
            name = "EV Charge Tracker",
            manufacturer = "EV Charge Tracker",
            model = "EV Charge Tracker",
            sw_version = "1"
        };

        await PublishDiscoveryObjectAsync($"homeassistant/sensor/{node}/meter_kwh/config", new
        {
            name = "Meter reading",
            unique_id = $"{node}_meter_kwh",
            state_topic = $"{_options.TopicPrefix.Trim('/')}/state/meter_kwh",
            unit_of_measurement = "kWh",
            device_class = "energy",
            state_class = "total_increasing",
            device
        }, cancellationToken);

        await PublishDiscoveryObjectAsync($"homeassistant/sensor/{node}/car_km/config", new
        {
            name = "Vehicle mileage",
            unique_id = $"{node}_car_km",
            state_topic = $"{_options.TopicPrefix.Trim('/')}/state/car_km",
            unit_of_measurement = "km",
            state_class = "total_increasing",
            device
        }, cancellationToken);

        await PublishDiscoveryObjectAsync($"homeassistant/sensor/{node}/charged_kwh/config", new
        {
            name = "Charged energy",
            unique_id = $"{node}_charged_kwh",
            state_topic = $"{_options.TopicPrefix.Trim('/')}/state/charged_kwh",
            unit_of_measurement = "kWh",
            device_class = "energy",
            state_class = "total_increasing",
            device
        }, cancellationToken);

        await PublishDiscoveryObjectAsync($"homeassistant/sensor/{node}/charging_cost/config", new
        {
            name = "Calculated charging cost",
            unique_id = $"{node}_charging_cost",
            state_topic = $"{_options.TopicPrefix.Trim('/')}/state/charging_cost",
            state_class = "total",
            device
        }, cancellationToken);

        await PublishDiscoveryObjectAsync($"homeassistant/sensor/{node}/cost_per_kwh/config", new
        {
            name = "Electricity cost per kWh",
            unique_id = $"{node}_cost_per_kwh",
            state_topic = $"{_options.TopicPrefix.Trim('/')}/state/cost_per_kwh",
            device
        }, cancellationToken);

        await PublishDiscoveryObjectAsync($"homeassistant/device_automation/{node}/charging_started/config", new
        {
            automation_type = "trigger",
            topic = $"{_options.TopicPrefix.Trim('/')}/event/charging_started",
            type = "charging_started",
            subtype = "charging",
            device
        }, cancellationToken);

        await PublishDiscoveryObjectAsync($"homeassistant/device_automation/{node}/charging_finished/config", new
        {
            automation_type = "trigger",
            topic = $"{_options.TopicPrefix.Trim('/')}/event/charging_finished",
            type = "charging_finished",
            subtype = "charging",
            device
        }, cancellationToken);
    }

    private async Task PublishDiscoveryObjectAsync(string topic, object payload, CancellationToken cancellationToken)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.Serialize(payload))
            .WithQualityOfServiceLevel(GetQoS())
            .WithRetainFlag(true)
            .Build();
        await _mqttClient!.PublishAsync(message, cancellationToken);
    }

    private Task HandleApplicationMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        try
        {
            var topic = args.ApplicationMessage.Topic;
            var expectedTopic = $"{_options.TopicPrefix.Trim('/')}/config/cost_per_kwh/set";
            if (!string.Equals(topic, expectedTopic, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            var text = args.ApplicationMessage.ConvertPayloadToString();
            if (!TryParseCostPayload(text, out var cost))
            {
                _logger.LogWarning("Rejected invalid MQTT cost-per-kWh value");
                return Task.CompletedTask;
            }

            _services.GetRequiredService<ChargingService>().SetKwCost(cost);
            _logger.LogInformation("Updated cost per kWh from MQTT");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rejected malformed MQTT cost-per-kWh payload");
        }

        return Task.CompletedTask;
    }

    public static bool TryParseCostPayload(string? payload, out decimal cost)
    {
        cost = 0m;
        var text = payload?.Trim();
        return !string.IsNullOrEmpty(text)
            && decimal.TryParse(
                text,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out cost)
            && cost >= 0m;
    }

    private MqttQualityOfServiceLevel GetQoS()
    {
        return _options.QoS switch
        {
            1 => MqttQualityOfServiceLevel.AtLeastOnce,
            2 => MqttQualityOfServiceLevel.ExactlyOnce,
            _ => MqttQualityOfServiceLevel.AtMostOnce
        };
    }

    private static string SanitizeNodeName(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '_');
        return new string(chars.ToArray()).Trim('_');
    }

    private sealed record MqttPublication(string Topic, string Payload);
}
