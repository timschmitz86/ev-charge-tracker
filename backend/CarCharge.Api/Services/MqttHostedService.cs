using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CarCharge.Api.Interfaces;
using CarCharge.Api.Models;

namespace CarCharge.Api.Services;

public sealed class MqttHostedService : IHostedService, IMqttPublisher
{
    private readonly MqttOptions _options;
    private readonly ILogger<MqttHostedService> _logger;
    private readonly IServiceProvider _services;
    private readonly Channel<MqttPublication> _publications = Channel.CreateUnbounded<MqttPublication>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private CancellationTokenSource? _lifetime;
    private Task? _worker;

    public MqttHostedService(
        Microsoft.Extensions.Options.IOptions<MqttOptions> options,
        ILogger<MqttHostedService> logger,
        IServiceProvider services)
    {
        _options = options.Value;
        _logger = logger;
        _services = services;
    }

    public Task StartAsync(CancellationToken cancellationToken)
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

        if (_options.QoS is < 0 or > 2)
        {
            _logger.LogWarning("MQTT QoS {QoS} is invalid; QoS 0 will be used", _options.QoS);
            _options.QoS = 0;
        }

        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _worker = Task.Run(() => RunAsync(_lifetime.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_lifetime is null)
        {
            return;
        }

        _lifetime.Cancel();
        if (_worker is not null)
        {
            try
            {
                await _worker.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public void PublishChargingStarted(ActiveSession session, decimal costPerKwh)
    {
        var payload = new
        {
            timestamp = session.CreatedAt.ToUniversalTime().ToString("O"),
            meter_kwh = session.MeterStart,
            car_km = session.KmStand,
            cost_per_kwh = costPerKwh
        };
        var json = JsonSerializer.Serialize(payload);
        Publish($"event/charging_started", json);
        Publish($"state/meter_kwh", session.MeterStart.ToString(CultureInfo.InvariantCulture));
        Publish($"state/car_km", session.KmStand.ToString(CultureInfo.InvariantCulture));
        Publish($"state/cost_per_kwh", costPerKwh.ToString(CultureInfo.InvariantCulture));
        Publish($"state/charging_active", "true");
    }

    public void PublishChargingFinished(ChargingEntry entry, decimal costPerKwh)
    {
        var payload = new
        {
            timestamp = entry.FinishedAt.ToUniversalTime().ToString("O"),
            meter_kwh = entry.MeterEnd,
            charged_kwh = entry.ChargedKwh,
            car_km = entry.KmStand,
            cost = entry.ChargedKwh * costPerKwh,
            cost_per_kwh = costPerKwh
        };
        var json = JsonSerializer.Serialize(payload);
        Publish($"event/charging_finished", json);
        Publish($"state/meter_kwh", entry.MeterEnd.ToString(CultureInfo.InvariantCulture));
        Publish($"state/car_km", entry.KmStand.ToString(CultureInfo.InvariantCulture));
        Publish($"state/charged_kwh", entry.ChargedKwh.ToString(CultureInfo.InvariantCulture));
        Publish($"state/charging_cost", (entry.ChargedKwh * costPerKwh).ToString(CultureInfo.InvariantCulture));
        Publish($"state/cost_per_kwh", costPerKwh.ToString(CultureInfo.InvariantCulture));
        Publish($"state/charging_active", "false");
    }

    public void PublishCostState(decimal costPerKwh)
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
        _publications.Writer.TryWrite(new MqttPublication($"{_options.TopicPrefix.Trim('/')}/{topicSuffix}", payload));
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var retryDelay = TimeSpan.FromSeconds(5);
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient? tcpClient = null;
            try
            {
                tcpClient = new TcpClient();
                await tcpClient.ConnectAsync(_options.Host, _options.Port, cancellationToken);
                await using var stream = await CreateConnectedStreamAsync(tcpClient, cancellationToken);
                await SendConnectAsync(stream, cancellationToken);
                var connack = await ReadPacketAsync(stream, cancellationToken);
                if (connack.Type != 2 || connack.Payload.Length < 2 || connack.Payload[1] != 0)
                {
                    _logger.LogError("MQTT broker rejected the connection");
                    throw new IOException("MQTT connection rejected");
                }

                await SendSubscribeAsync(stream, cancellationToken);
                await PublishDiscoveryAsync(stream, cancellationToken);
                PublishCostState(GetChargingService().GetKwCost());
                _logger.LogInformation("Connected to MQTT broker {Host}:{Port}", _options.Host, _options.Port);

                var readTask = ReadLoopAsync(stream, cancellationToken);
                var lastPing = DateTime.UtcNow;
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (readTask.IsCompleted)
                    {
                        await readTask;
                        throw new IOException("MQTT connection closed");
                    }

                    if (_publications.Reader.TryRead(out var publication))
                    {
                        await SendPublishAsync(stream, publication.Topic, publication.Payload, cancellationToken);
                    }
                    else
                    {
                        await Task.Delay(100, cancellationToken);
                    }

                    if (DateTime.UtcNow - lastPing >= TimeSpan.FromSeconds(_options.KeepaliveSeconds))
                    {
                        await SendPingAsync(stream, cancellationToken);
                        lastPing = DateTime.UtcNow;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MQTT unavailable; charging tracking remains operational");
            }
            finally
            {
                tcpClient?.Dispose();
            }

            try
            {
                await Task.Delay(retryDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<Stream> CreateConnectedStreamAsync(TcpClient tcpClient, CancellationToken cancellationToken)
    {
        var networkStream = tcpClient.GetStream();
        if (!_options.UseTls)
        {
            return networkStream;
        }

        var ssl = new SslStream(networkStream, leaveInnerStreamOpen: false);
        var auth = new SslClientAuthenticationOptions
        {
            TargetHost = _options.Host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        };

        if (!string.IsNullOrWhiteSpace(_options.TlsCaFile))
        {
            var caCert = X509CertificateLoader.LoadCertificateFromFile(_options.TlsCaFile);
            auth.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust
            };
            auth.CertificateChainPolicy.CustomTrustStore.Add(caCert);
        }

        await ssl.AuthenticateAsClientAsync(auth, cancellationToken);
        return ssl;
    }

    private ChargingService GetChargingService()
    {
        return _services.GetRequiredService<ChargingService>();
    }

    private async Task SendConnectAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var payload = new MemoryStream();
        WriteUtf(payload, "MQTT");
        payload.WriteByte(4);
        byte flags = 0x02;
        if (!string.IsNullOrEmpty(_options.Username))
        {
            flags |= 0x80;
        }
        if (!string.IsNullOrEmpty(_options.Password))
        {
            flags |= 0x40;
        }
        payload.WriteByte(flags);
        payload.WriteByte((byte)(_options.KeepaliveSeconds >> 8));
        payload.WriteByte((byte)(_options.KeepaliveSeconds & 0xff));
        WriteUtf(payload, _options.ClientId);
        if (!string.IsNullOrEmpty(_options.Username))
        {
            WriteUtf(payload, _options.Username);
        }
        if (!string.IsNullOrEmpty(_options.Password))
        {
            WriteUtf(payload, _options.Password);
        }
        await SendPacketAsync(stream, 0x10, payload.ToArray(), cancellationToken);
    }

    private async Task SendSubscribeAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var payload = new MemoryStream();
        payload.WriteByte(0);
        payload.WriteByte(1);
        WriteUtf(payload, $"{_options.TopicPrefix.Trim('/')}/config/cost_per_kwh/set");
        payload.WriteByte(0);
        await SendPacketAsync(stream, 0x82, payload.ToArray(), cancellationToken);
    }

    private async Task PublishDiscoveryAsync(Stream stream, CancellationToken cancellationToken)
    {
        var node = SanitizeNodeName(_options.ClientId);
        var device = JsonSerializer.Serialize(new
        {
            identifiers = new[] { node },
            name = "EV Charge Tracker",
            manufacturer = "EV Charge Tracker",
            model = "EV Charge Tracker",
            sw_version = "1"
        });

        await PublishDiscoverySensorAsync(stream, node, "meter_kwh", "Meter reading", "kWh", "energy", "total_increasing", "meter_kwh", device, cancellationToken);
        await PublishDiscoverySensorAsync(stream, node, "car_km", "Vehicle mileage", "km", null, "total_increasing", "car_km", device, cancellationToken);
        await PublishDiscoverySensorAsync(stream, node, "charged_kwh", "Charged energy", "kWh", "energy", "total_increasing", "charged_kwh", device, cancellationToken);
        await PublishDiscoverySensorAsync(stream, node, "charging_cost", "Calculated charging cost", null, null, "total", "charging_cost", device, cancellationToken);
        await PublishDiscoverySensorAsync(stream, node, "cost_per_kwh", "Electricity cost per kWh", null, null, null, "cost_per_kwh", device, cancellationToken);

        await PublishDiscoveryJsonAsync(stream,
            $"homeassistant/device_automation/{node}/charging_started/config",
            new
            {
                automation_type = "trigger",
                topic = $"{_options.TopicPrefix.Trim('/')}/event/charging_started",
                type = "charging_started",
                subtype = "charging",
                payload = "charging_started",
                device
            },
            cancellationToken);
        await PublishDiscoveryJsonAsync(stream,
            $"homeassistant/device_automation/{node}/charging_finished/config",
            new
            {
                automation_type = "trigger",
                topic = $"{_options.TopicPrefix.Trim('/')}/event/charging_finished",
                type = "charging_finished",
                subtype = "charging",
                payload = "charging_finished",
                device
            },
            cancellationToken);
    }

    private async Task PublishDiscoverySensorAsync(
        Stream stream,
        string node,
        string key,
        string name,
        string? unit,
        string? deviceClass,
        string? stateClass,
        string topicKey,
        string deviceJson,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["unique_id"] = $"{node}_{key}",
            ["state_topic"] = $"{_options.TopicPrefix.Trim('/')}/state/{topicKey}",
            ["device"] = JsonSerializer.Deserialize<object>(deviceJson)
        };
        if (!string.IsNullOrEmpty(unit)) payload["unit_of_measurement"] = unit;
        if (!string.IsNullOrEmpty(deviceClass)) payload["device_class"] = deviceClass;
        if (!string.IsNullOrEmpty(stateClass)) payload["state_class"] = stateClass;
        await PublishDiscoveryJsonAsync(stream, $"homeassistant/sensor/{node}/{key}/config", payload, cancellationToken);
    }

    private async Task PublishDiscoveryJsonAsync(Stream stream, string topic, object payload, CancellationToken cancellationToken)
    {
        await SendPublishAsync(stream, topic, JsonSerializer.Serialize(payload), cancellationToken, retain: true);
    }

    private async Task SendPublishAsync(Stream stream, string topic, string payload, CancellationToken cancellationToken, bool? retain = null)
    {
        var qos = Math.Clamp(_options.QoS, 0, 1);
        using var body = new MemoryStream();
        WriteUtf(body, topic);
        if (qos == 1)
        {
            body.WriteByte(0);
            body.WriteByte(1);
        }
        body.Write(payload.Length == 0 ? [] : Encoding.UTF8.GetBytes(payload));
        byte header = 0x30;
        if ((retain ?? _options.Retain) && qos == 0) header |= 0x01;
        if (qos == 1) header |= 0x02;
        await SendPacketAsync(stream, header, body.ToArray(), cancellationToken);
    }

    private async Task SendPingAsync(Stream stream, CancellationToken cancellationToken)
    {
        await SendPacketAsync(stream, (byte)0xc0, [], cancellationToken);
    }

    private async Task SendPacketAsync(Stream stream, byte fixedHeader, byte[] payload, CancellationToken cancellationToken)
    {
        var packet = new byte[1 + 4 + payload.Length];
        packet[0] = fixedHeader;
        var offset = 1;
        var remaining = payload.Length;
        do
        {
            var encoded = (byte)(remaining % 128);
            remaining /= 128;
            if (remaining > 0) encoded |= 0x80;
            packet[offset++] = encoded;
        } while (remaining > 0);

        payload.CopyTo(packet, offset);
        await stream.WriteAsync(packet.AsMemory(0, offset + payload.Length), cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private async Task ReadLoopAsync(Stream stream, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var packet = await ReadPacketAsync(stream, cancellationToken);
            if (packet.Type == 3)
            {
                ProcessPublish(packet.Header, packet.Payload);
            }
        }
    }

    private async Task<MqttPacket> ReadPacketAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[1];
        await ReadExactAsync(stream, header, cancellationToken);
        var remainingLength = 0;
        var multiplier = 1;
        for (var i = 0; i < 4; i++)
        {
            var encoded = new byte[1];
            await ReadExactAsync(stream, encoded, cancellationToken);
            remainingLength += (encoded[0] & 127) * multiplier;
            if ((encoded[0] & 128) == 0) break;
            multiplier *= 128;
        }

        var payload = new byte[remainingLength];
        await ReadExactAsync(stream, payload, cancellationToken);
        return new MqttPacket(header[0], (byte)(header[0] >> 4), payload);
    }

    private async Task ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[total..], cancellationToken);
            if (read == 0) throw new EndOfStreamException();
            total += read;
        }
    }

    private void ProcessPublish(byte header, byte[] packetPayload)
    {
        try
        {
            var topicLength = (packetPayload[0] << 8) | packetPayload[1];
            var topic = Encoding.UTF8.GetString(packetPayload, 2, topicLength);
            var offset = 2 + topicLength;
            var expectedSetTopic = $"{_options.TopicPrefix.Trim('/')}/config/cost_per_kwh/set";
            if (!string.Equals(topic, expectedSetTopic, StringComparison.Ordinal))
            {
                return;
            }

            var qos = (header >> 1) & 0x03;
            if (qos == 1 || qos == 2)
            {
                offset += 2;
            }
            var text = Encoding.UTF8.GetString(packetPayload, offset, packetPayload.Length - offset).Trim();
            if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) || cost < 0)
            {
                _logger.LogWarning("Rejected invalid MQTT cost-per-kWh value");
                return;
            }

            GetChargingService().SetKwCost(cost, fromRemote: true);
            _logger.LogInformation("Updated cost per kWh from MQTT");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rejected malformed MQTT cost-per-kWh payload");
        }
    }

    private static void WriteUtf(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        stream.WriteByte((byte)(bytes.Length >> 8));
        stream.WriteByte((byte)(bytes.Length & 0xff));
        stream.Write(bytes);
    }

    private static string SanitizeNodeName(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '_');
        return new string(chars.ToArray()).Trim('_');
    }

    private sealed record MqttPacket(byte Header, byte Type, byte[] Payload);

    private sealed record MqttPublication(string Topic, string Payload);
}
