namespace CarCharge.Api.Models;

public class MqttOptions
{
    public const string SectionName = "Mqtt";

    public bool Enabled { get; set; } = false;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1883;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string TopicPrefix { get; set; } = "ev-charge-tracker";
    public bool UseTls { get; set; } = false;
    public string? TlsCaFile { get; set; }
    public string ClientId { get; set; } = "ev-charge-tracker";
    public int KeepaliveSeconds { get; set; } = 60;
    public int QoS { get; set; } = 0;
    public bool Retain { get; set; } = false;
}
