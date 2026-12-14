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
    }
}