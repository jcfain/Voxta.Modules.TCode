using System.ComponentModel.DataAnnotations;
using Voxta.Modules.TCode.Models;

namespace Voxta.Modules.TCode.Models
{
    public enum ConnectionType
    {
        Serial,
        UDP,
        WebSocket
    }

    public class DeviceActions
    {
        public const string Stroke = "stroke";
        public const string Stop = "stop";
        public const string Connect = "connect";
        public const string Disconnect = "disconnect";
        public const string Wait = "wait";
    }

    public class Device
    {
        public readonly Dictionary<ChannelID, Channel> ChannelsMap;

        // ---------- Connection ----------
        // How the device is reached, copied from the configured UserDevice when
        // the device is built from settings. Kept on the device object itself so
        // everything about one device (channels, connection) lives together and
        // the service never has to reach back into the settings record.

        /// <summary>How the device is reached (serial port, UDP, or WebSocket).</summary>
        public ConnectionType ConnectionType { get; } = ConnectionType.Serial;

        /// <summary>Serial device path (e.g. /dev/ttyUSB0 or COM3); used for Serial connections.</summary>
        public string SerialPort { get; } = string.Empty;

        /// <summary>Host name or IP address; used for UDP and WebSocket connections.</summary>
        public string NetworkAddress { get; } = "tcode.local";

        /// <summary>UDP or WebSocket port.</summary>
        public int NetworkPort { get; } = 80;

        /// <summary>
        /// Build a device from its settings record: the full predefined channel
        /// map plus the connection parameters (type, serial port, network
        /// address/port). Every device carries the same predefined channels;
        /// which ones are active is decided by the per-channel enabled flags in
        /// the settings (applied by the service after construction), so the user
        /// simply enables the channels their hardware actually has.
        /// </summary>
        public Device(UserDevice config)
        {
            ChannelsMap = new()
            {
                { ChannelID.Stroke, ChannelDefault.Stroke },
                { ChannelID.Surge, ChannelDefault.Surge },
                { ChannelID.Sway, ChannelDefault.Sway },
                { ChannelID.Twist, ChannelDefault.Twist },
                { ChannelID.Roll, ChannelDefault.Roll },
                { ChannelID.Pitch, ChannelDefault.Pitch },
                { ChannelID.SuckLevel, ChannelDefault.Suck },
                { ChannelID.Lube, ChannelDefault.Lube },
                { ChannelID.Vibe1, ChannelDefault.Vibe1 },
                { ChannelID.Vibe2, ChannelDefault.Vibe2 },
            };

            ConnectionType = config.ConnectionType;
            SerialPort = config.SerialPort;
            NetworkAddress = config.NetworkAddress;
            NetworkPort = config.NetworkPort;
        }
    }
}