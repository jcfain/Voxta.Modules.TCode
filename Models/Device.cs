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

    public enum DeviceType
    {
        SSR1,
        SSR2,
        OSR2,
        OSR6,
        TVIBE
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
        public readonly DeviceType type;
        public readonly Dictionary<ChannelID, Channel> ChannelsMap;

        // ---------- Connection ----------
        // How the device is reached, copied from the configured UserDevice when
        // the device is built from settings. Kept on the device object itself so
        // everything about one device (type, channels, connection) lives together
        // and the service never has to reach back into the settings record.

        /// <summary>How the device is reached (serial port, UDP, or WebSocket).</summary>
        public ConnectionType ConnectionType { get; } = ConnectionType.Serial;

        /// <summary>Serial device path (e.g. /dev/ttyUSB0 or COM3); used for Serial connections.</summary>
        public string SerialPort { get; } = string.Empty;

        /// <summary>Host name or IP address; used for UDP and WebSocket connections.</summary>
        public string NetworkAddress { get; } = "tcode.local";

        /// <summary>UDP or WebSocket port.</summary>
        public int NetworkPort { get; } = 80;

        /// <summary>
        /// Build a device with just its channel map (no connection info). Used
        /// where only the channels matter, e.g. the settings form's capability
        /// builder.
        /// </summary>
        public Device(DeviceType type)
        {
            this.type = type;
            switch (type)
            {
                case DeviceType.SSR1:
                case DeviceType.SSR2:
                {
                    ChannelsMap = new()
                    {
                        { ChannelID.Stroke, ChannelDefault.Stroke },
                        { ChannelID.Twist, ChannelDefault.Twist }
                    };
                }
                 break;
                case DeviceType.OSR2:
                {
                    ChannelsMap = new()
                    {
                        { ChannelID.Stroke, ChannelDefault.Stroke },
                        { ChannelID.Twist, ChannelDefault.Twist },
                        { ChannelID.Roll, ChannelDefault.Roll },
                        { ChannelID.Pitch, ChannelDefault.Pitch }
                    };
                }
                break;
                case DeviceType.TVIBE:
                {
                     ChannelsMap = [];
                }
                break;
                default:
                {   
                    ChannelsMap = new()
                    {
                        { ChannelID.Stroke, ChannelDefault.Stroke },
                        { ChannelID.Surge, ChannelDefault.Surge },
                        { ChannelID.Sway, ChannelDefault.Sway },
                        { ChannelID.Twist, ChannelDefault.Twist },
                        { ChannelID.Roll, ChannelDefault.Roll },
                        { ChannelID.Pitch, ChannelDefault.Pitch }
                    };    
                }
                break;
            }
            if(type != DeviceType.TVIBE)
            {
                ChannelsMap.Add(ChannelID.SuckLevel, ChannelDefault.Suck);
                ChannelsMap.Add(ChannelID.Lube, ChannelDefault.Lube);
            }
            ChannelsMap.Add(ChannelID.Vibe1, ChannelDefault.Vibe1);
            ChannelsMap.Add(ChannelID.Vibe2, ChannelDefault.Vibe2);
        }

        /// <summary>
        /// Build a device from its settings record: the channel map for the
        /// device type plus the connection parameters (type, serial port,
        /// network address/port), so the device object carries everything
        /// needed to reach and drive it.
        /// </summary>
        public Device(DeviceType type, UserDevice config) : this(type)
        {
            ConnectionType = config.ConnectionType;
            SerialPort = config.SerialPort;
            NetworkAddress = config.NetworkAddress;
            NetworkPort = config.NetworkPort;
        }
    }
}