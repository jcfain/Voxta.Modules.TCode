# Voxta.Modules.TCode

A Voxta module for controlling TCode compatible devices for physical interaction via Serial, UDP, or WebSocket connections.

## Overview

This module ports the original Voxta.TCode Provider App to a Voxta Module architecture. Instead of running as a separate executable connecting via WebSocket, this module runs directly inside the Voxta Server.

## Features

- Control TCode devices (stroke, twist, vibe, suction, etc.) over Serial, UDP, or WebSocket
- Multiple named devices, each with its own connection and channel configuration
- Every device carries the full predefined channel set; the user enables the channels their hardware has
- Automatic device control loop
- Chat augmentation integration

## Installation

### From Source (Development)

1. Build the module:
```bash
dotnet build
```

2. In Voxta, go to **Settings** → **AI Setup** → **Module Sources**
3. **Add source**, browse to the project folder, and **Add**
4. Voxta opens **Local Development Modules** — click **Install now**

The module appears in **Add Modules** with a "Dev" badge. After a change, build again with Voxta
running and click **Apply** — no restart needed.

### From a GitHub Release

Add `jcfain/Voxta.Modules.TCode` under **Settings** → **AI Setup** → **Module Sources**. Its
modules show in **Add Modules** with a Download tag, and Voxta offers the newest release whose Voxta
range fits your version, with a build for your machine. (GitHub sources come from the GitHub module,
which Voxta Lite does not have.)

### From a Package File

1. Publish the module:
```bash
dotnet publish -c Release -p:VoxtaModulePack=dist
```

2. Install the generated `.zip` (or the built `.dll`) through Voxta's module installer

## Configuration

The module settings page is rendered by Voxta from the form fields declared in
`Configuration/ModuleConfigurationProvider.cs`. It contains:

1. **Devices** — one collapsible section per configured device:
   - **Device name** — identifies the device in the chat (`/tcode devices`, `/tcode connect <name>`)
     and in the settings UI.
   - **Connection type** — Serial / UDP / WebSocket, with **Serial port** (used by Serial) and
     **Network address** / **Network port** (used by UDP and WebSocket).
   - **Channels** — the full predefined channel set (stroke, surge, sway, twist, roll, pitch,
     suction, lube, vibrators 1-2):
     - a toggle per channel — enable only the channels your hardware actually has; disabled
       channels are never sent to the device, and
     - min/max range sliders for the motion channels, setting the physical limits each channel
       may travel.
   - **Add / remove device** buttons manage the list.
2. **Behavior** — auto-reply delay, and the slowest/fastest step intervals used to map speed to
   device timing.

Every field is listed in `FieldsRequiringReload`, so changing any of them re-initializes the device
service (and reconnects) automatically. A built-in default device (serial `/dev/ttyUSB0`, stroke +
twist enabled) is used until you configure your own, so a fresh install works without editing
anything. The active device can also be switched from within a chat with `/tcode connect <name>`.

### How settings reach the device

`ModuleConfigurationProvider.ToSettings(ISettingsSource)` converts the stored form values into the
typed `TCodeModuleSettings` record (one `DeviceSettings` entry per configured device).
`TCodeChatAugmentationsService.InitializeAsync` calls it and binds the result to `TCodeService`,
which builds the active device's channel map from the full predefined channel set, applies the
per-channel limits, and auto-connects.

## Channels

Every device carries the same predefined channel set, and the user enables the channels their
hardware actually has in the module settings:

- **Stroke** — the primary linear motion channel
- **Surge**, **Sway** — secondary linear channels
- **Twist**, **Roll**, **Pitch** — rotation channels
- **Suction**, **Lube** — on/off style channels
- **Vibe 1**, **Vibe 2** — vibration motors

Disabled channels are never included in the TCode lines sent to the device, so a device with only
stroke and twist simply ignores the rest of the channel set.

## Chat commands

Type `/tcode help` in chat (the `/`, `!`, or `#` prefix is optional) to see the full command list
in conversation.

### Manual commands

Commands you type yourself; they are executed immediately and the character reacts to them
naturally in its reply.

| Command | What it does |
|---------|--------------|
| `tcode help` | Show the full command list |
| `tcode stop` | Stop all movement immediately |
| `tcode connect` | Connect to the active device |
| `tcode connect <name>` | Switch to another configured device and connect |
| `tcode disconnect` | Disconnect from the device |
| `tcode devices` | List the configured devices and the active one |
| `tcode pattern <range> <position> <speed> [phase]` | Set the motion directly (values 0-100) |
| `tcode pattern save <name>` | Save the current motion as a named pattern |
| `tcode story on [interactive] [topic]` | Start story mode (`interactive` adds questions/decision points) |
| `tcode story pause` / `tcode story resume` | Pause or continue a story |
| `tcode story off` | End story mode |

### AI commands

You don't type these — just say what you want in natural words and the character acts, using the
module's tools:

| You say | The character uses |
|---------|--------------------|
| "move / tease / slow down ..." | `tcode_stroke` — drives the device channels |
| "stop / pause" | `tcode_stop` — stops everything immediately |
| "connect / disconnect" | `tcode_connect` / `tcode_disconnect` |
| "tell me a story" | `tcode_story` — story mode |
| "I like this, remember it" | `tcode_save_pattern` — saves the current motion (needs pattern memory) |
| "forget that pattern" | `tcode_delete_pattern` (needs pattern memory) |
| "I like / dislike ..." | `tcode_save_preference` — remembers it across all characters (needs pattern memory) |
| "forget that preference" | `tcode_delete_preference` (needs pattern memory) |

The memory commands are only available when **Remember patterns & preferences** is enabled in the
module settings.

## Architecture

### Module Structure

```
Voxta.Modules.TCode/
├── VoxtaModule.cs                 # Module entry point
├── TCodeConstants.cs              # Service, tool and augmentation names
├── module.json                    # Module metadata
├── global.json                    # Pinned .NET SDK
├── Directory.Build.props          # Deterministic, locked-restore build settings
├── packages.lock.json             # Locked NuGet packages
├── .github/workflows/             # build, dev build, release, edit release, bump voxta
├── Configuration/
│   └── ModuleConfigurationProvider.cs
├── ChatAugmentations/
│   ├── TCodeChatAugmentationInstance.cs
│   ├── TCodeActionInferenceAugmentation.cs
│   └── TCodeStoryEngine.cs
├── Services/
│   ├── TCodeService.cs            # Core device control logic
│   ├── TCodeChatAugmentationsService.cs
│   ├── PatternMemoryStore.cs
│   └── PreferenceMemoryStore.cs
├── Models/
│   ├── Channel.cs
│   ├── Device.cs
│   ├── ChannelTarget.cs
│   ├── SavedPattern.cs
│   ├── SavedPreference.cs
│   ├── MathExtension.cs
│   └── TCodeModuleSettings.cs
└── Helper/
    ├── ConnectionHandler.cs
    ├── WSClient.cs
    ├── TCodeChannelSchema.cs
    ├── TCodeStrokeArguments.cs
    └── Util.cs
```

## Development

### Building

```bash
dotnet build
```

### Testing

1. Build with Voxta running
2. Click **Apply** on the module's source page to reload
3. No restart required - changes take effect immediately

Pushes to the `development` branch also run the **dev build** workflow, which uploads the packed
module as a downloadable artifact (**Actions** → the run → **Artifacts**) for testing without
cutting a release.

### Publishing

The repository publishes through GitHub releases (see
[Publishing a module](https://doc.voxta.ai/docs/developers/modules/publishing)):

1. Bump `version` in `module.json`, commit.
2. `git tag v0.0.1 && git push --tags` — the tag must match `module.json`.
3. The **release** workflow packs the module, attests the zip, and creates the GitHub release with
   `Voxta.Modules.TCode-<version>-any.zip` and `voxta-module.json`.

To pack locally without releasing:

```bash
dotnet publish -c Release -p:VoxtaModulePack=dist
```

This writes the installable `.zip` and `voxta-module.json` to `dist/`.

## Requirements

- Voxta Full (GitHub module sources come from the GitHub module, which Lite does not have)
- Administrator privileges (for installation)
- .NET 11 SDK (11.0.100 or later, per `global.json`)
- Voxta SDK Modules 1.13.0 or later

## License

This module is released under the GNU General Public License v3.0 — see [LICENSE](LICENSE).

## Credits

Original Provider App concept and implementation.
Module port for Voxta Server architecture.

## Support

For issues and questions, please open an issue on the repository.