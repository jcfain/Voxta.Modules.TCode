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

The module settings page is rendered by Voxta from the form fields declared in
`Configuration/ModuleConfigurationProvider.cs`. It contains:

1. **Device** — a dropdown of the supported device models (SSR1, SSR2, OSR2, OSR6, TVIBE).
2. **Connection** — a dropdown (Serial / UDP / WebSocket):
   - **Serial port** — e.g. `/dev/ttyUSB0` on Linux, `COM3` on Windows (greyed out unless Serial is picked).
   - **Network address** / **Network port** — used for UDP and WebSocket (greyed out while Serial is picked).
3. **Channels** — generated dynamically from the selected device type:
   - a toggle per channel (stroke, surge, sway, twist, roll, pitch, suction, lube, vibrators), and
   - min/max range sliders for the motion channels, setting the physical limits each channel may travel.
   Changing the device type and saving re-renders this section with that device's channels.
4. **Behavior** — auto-reply delay, and the slowest/fastest step intervals used to map speed to device timing.

Every field is listed in `FieldsRequiringReload`, so changing any of them re-initializes the device
service (and reconnects) automatically. Sensible defaults are seeded (SSR2 over `/dev/ttyUSB0`,
stroke + twist enabled), so a fresh install works without editing anything.

### How settings reach the device

`ModuleConfigurationProvider.ToSettings(ISettingsSource)` converts the stored form values into the
typed `TCodeModuleSettings` record. `TCodeChatAugmentationsService.InitializeAsync` calls it and
binds the result to `TCodeService`, which builds the device channel map, applies the per-channel
limits, and auto-connects.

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