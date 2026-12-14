# Voxta.TCode Module

A Voxta module for controlling TCode compatible devices for physical interaction via Serial, UDP, or WebSocket connections.

## Overview

This module ports the original Voxta.TCode Provider App to a Voxta Module architecture. Instead of running as a separate executable connecting via WebSocket, this module runs directly inside the Voxta Server.

## Features

- Control TCode devices (SSR1, SSR2, OSR2, OSR6, TVIBE)
- Multiple connection types: Serial, UDP, WebSocket
- Configurable device channels (stroke, surge, sway, twist, roll, pitch, suck, lube, vibe)
- Automatic device control loop
- Chat augmentation integration

## Installation

### From Source (Development)

1. Build the module:
```bash
dotnet build
```

2. In Voxta, go to **Add Modules** → **Add Custom Module**
3. Add the project folder or build output as a dev folder
4. Click **Apply**

The module will appear in Add Modules with a "Dev" badge.

### From Published Package

1. Publish the module:
```bash
dotnet publish -c Release -p:VoxtaModulePack=dist
```

2. Install the generated `.zip` file through Voxta's module installer

## Configuration

After installation, configure the module in Voxta settings:

1. **Selected Device**: Name of the device to use
2. **Devices Configuration**: JSON array of device configurations
3. **Auto-Reply Delay**: Milliseconds before auto-reply (-1 to disable)

### Device Configuration Example

```json
[
  {
    "Name": "My Device",
    "ConnectionType": "Serial",
    "SerialPort": "/dev/ttyUSB0",
    "NetworkAddress": "",
    "NetworkPort": 0,
    "DeviceType": "SSR2",
    "StrokeEnabled": true,
    "StrokeMin": 0,
    "StrokeMax": 9999,
    "SurgeEnabled": false,
    "SwayEnabled": false,
    "TwistEnabled": true,
    "TwistMin": 0,
    "TwistMax": 9999,
    "RollEnabled": false,
    "PitchEnabled": false,
    "SuckEnabled": false,
    "LubeEnabled": false,
    "Vibe1Enabled": true,
    "Vibe2Enabled": false,
    "MaxInterval": 1000,
    "MinInterval": 100
  }
]
```

## Connection Types

### Serial
- Set `ConnectionType` to `"Serial"`
- Set `SerialPort` to your serial port (e.g., `/dev/ttyUSB0` on Linux, `COM3` on Windows)

### UDP
- Set `ConnectionType` to `"UDP"`
- Set `NetworkAddress` and `NetworkPort`

### WebSocket
- Set `ConnectionType` to `"WebSocket"`
- Set `NetworkAddress` and `NetworkPort`

## Device Types

- **SSR1**: Stroke and Twist channels
- **SSR2**: Stroke and Twist channels
- **OSR2**: Stroke, Twist, Roll, and Pitch channels
- **OSR6**: All channels (Stroke, Surge, Sway, Twist, Roll, Pitch)
- **TVIBE**: Vibe channels only

## Architecture

### Module Structure

```
Voxta.Modules.TCode/
├── VoxtaModule.cs                 # Module entry point
├── module.json                    # Module metadata
├── Configuration/
│   └── ModuleConfigurationProvider.cs
├── Services/
│   ├── TCodeService.cs           # Core device control logic
│   └── TCodeChatAugmentationsService.cs
├── Models/
│   ├── Channel.cs
│   ├── Device.cs
│   ├── ChannelTarget.cs
│   ├── MathExtension.cs
│   └── TCodeModuleSettings.cs
└── Helper/
    ├── ConnectionHandler.cs
    ├── WSClient.cs
    └── Util.cs
```

### Key Differences from Provider App

| Provider App | Module |
|-------------|--------|
| Separate executable | Runs inside Voxta Server |
| WebSocket connection | Direct in-process access |
| `IRemoteChatSession` | Service injection |
| `appsettings.json` | Module settings system |
| `ProviderBase` class | `IVoxtaModule` interface |

## Development

### Building

```bash
dotnet build
```

### Testing

1. Build with Voxta running
2. Use "Apply" in the Custom Modules page to reload
3. No restart required - changes take effect immediately

### Publishing

```bash
dotnet publish -c Release -p:VoxtaModulePack=dist
```

This creates a distributable package in the `dist` folder.

## Requirements

- Voxta Full (for custom modules)
- Administrator privileges (for installation)
- .NET 10.0 or later
- Voxta SDK Modules 1.13.0 or later

## License

[Your License Here]

## Credits

Original Provider App concept and implementation.
Module port for Voxta Server architecture.

## Support

For issues and questions, please open an issue on the repository.