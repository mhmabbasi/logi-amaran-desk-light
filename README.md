# Desk Light for the Logitech MX Master 4 Actions Ring

Control an **amaran / Aputure Sidus-mesh light** (tested on the amaran Verge Max) from the **Actions Ring** of a Logitech MX Master 4, directly over Bluetooth. The amaran Desktop app does **not** need to run.

| Action on the ring's **Desk Light** bubble | Result |
|---|---|
| Click | Light on / off |
| Main (vertical) wheel while hovering | Brightness, 2 % per tick |
| Thumb (horizontal) wheel while hovering | Colour temperature, 100 K per tick |

While you change a value, a large pop-up next to the cursor shows the brightness in % and the colour temperature in Kelvin. The row you are changing is highlighted. The pop-up hides 1.5 s after the last tick.

<p>
  <img src="docs/popup-bri.png" alt="Pop-up while changing brightness" width="356">
  <img src="docs/popup-k.png" alt="Pop-up while changing colour temperature" width="356">
</p>

Ring icons: <img src="src/Resources/light_on.svg" width="40" alt="on"> on, <img src="src/Resources/light_off.svg" width="40" alt="off"> off, <img src="src/Resources/light_offline.svg" width="40" alt="offline"> not connected.

> Unofficial project. The light protocol was reverse-engineered by the community. It is not affiliated with, endorsed by or supported by Logitech, Aputure or amaran. Use at your own risk.

## Requirements

- Windows 10 or 11 with Bluetooth LE
- [Logi Options+](https://www.logitech.com/software/logi-options-plus.html) with the Logi Plugin Service **6.4 or newer** (it runs plugins on .NET 10)
- A Logitech mouse with the **Actions Ring** (e.g. MX Master 4)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build
- An amaran / Aputure light that uses the Sidus Bluetooth mesh, **paired once in the amaran Desktop app** on the same PC. The plugin reuses the mesh keys the app created.

## Setup

### 1. Get the code

```powershell
git clone https://github.com/mhmabbasi/logi-amaran-desk-light.git
cd logi-amaran-desk-light
```

### 2. Import your light network keys

`MeshTool` reads the mesh keys and your lights from amaran Desktop's own database (`amaran.db`) and writes them to `%LOCALAPPDATA%\DeskLightPlugin\mesh.json`. Each user imports their **own** keys; none are stored in this repository.

```powershell
cd tools\MeshTool
dotnet run -- import                 # or: dotnet run -- import "C:\path\to\amaran.db"
```

### 3. Close amaran Desktop and test

A light accepts one Bluetooth proxy connection at a time, so quit amaran Desktop (also from the system tray) first.

```powershell
dotnet run -- status
dotnet run -- on
dotnet run -- bri 40                 # brightness 0-100 %
dotnet run -- cct 3200 40            # colour temperature in K, optional brightness
dotnet run -- off
```

If this works, the plugin will work too. You can remove amaran Desktop from Windows startup. Keep it installed for firmware updates and pairing new lights.

### 4. Build the plugin

```powershell
cd ..\..\src
dotnet build
```

The build registers the output folder with the Logi Plugin Service (it writes `%LOCALAPPDATA%\Logi\LogiPluginService\Plugins\DeskLightPlugin.link`).

### 5. Restart the Logi Plugin Service

Open Task Manager, end **LogiPluginService** (it restarts by itself), or in PowerShell:

```powershell
Get-Process LogiPluginService, LogiPluginServiceExt -ErrorAction SilentlyContinue | Stop-Process -Force
```

### 6. Put it on the Actions Ring

In Logi Options+, open your mouse → **Actions Ring** → edit a slot → **Plugins** → **Desk Light (amaran)**, and add **Desk Light**.

If clicking the bubble does not toggle the light (some Options+ versions only bind the scroll part of an adjustment), set the slot's click and scroll actions by hand:

1. Quit Logi Options+ and back up the profile file:
   `%LOCALAPPDATA%\Logi\LogiPluginService\Applications\Loupedeck72\@_defaultwin\Profiles\<id>\ProfileInfo.json`
2. In the slot that holds Desk Light, set
   ```json
   "pressAction":  "$DeskLight___Loupedeck.DeskLightPlugin.ToggleDeskLightCommand",
   "rotateAction": "$DeskLight___Loupedeck.DeskLightPlugin.DeskLightAdjustment"
   ```
3. Restart the Logi Plugin Service (step 5).

Other actions in the plugin: **Desk Light On/Off** (click toggle), **Desk Light On**, **Desk Light Off**, and **Desk Light Tone** (scroll changes only colour temperature), for rings or devices where you prefer separate buttons.

## Settings

`%LOCALAPPDATA%\DeskLightPlugin\config.json` is created on first run. Restart the Logi Plugin Service after editing it.

| Setting | Default | Meaning |
|---|---|---|
| `Lights` | `[]` | Which lights to control: parts of their names (as in amaran Desktop) or mesh addresses from `mesh.json`. Empty = all imported lights. Example: `["Verge"]` |
| `BrightnessStepPercent` | `2` | Brightness change per wheel tick |
| `MinBrightnessPercent` | `1` | Lowest brightness the wheel goes to |
| `KelvinStep` | `100` | Colour temperature change per wheel tick |
| `MinKelvin` / `MaxKelvin` | `2700` / `6500` | Your light's colour temperature range |
| `ToneWheelControlIds` | `[]` | Extra encoder control ids that should change colour temperature (normally not needed: the thumb wheel is detected automatically) |

## How it works

```
Actions Ring -> Logi Plugin Service -> DeskLightPlugin.dll
  -> Windows Bluetooth LE (GATT Mesh Proxy service 0x1828) -> Sidus / Telink mesh -> light
```

- The plugin connects once to the light's Bluetooth Mesh Proxy and keeps the link open, reconnecting when needed.
- Commands are Bluetooth Mesh access messages, encrypted with your network's keys, carrying amaran's Telink vendor opcode `0x26` (on/off, brightness, CCT). Status replies are decrypted so the icon and values stay in sync.
- The Logi plugin API reports both mouse wheels identically, so the plugin uses a low-level mouse hook (`WH_MOUSE_LL`) to see whether the last tick came from the vertical or the horizontal wheel. The hook only records timestamps; it never blocks or changes input.
- The pop-up is a click-through, topmost window that never takes focus.

## Files on your PC

| File | Contents |
|---|---|
| `%LOCALAPPDATA%\DeskLightPlugin\mesh.json` | **Your light network's keys** and light list. Treat it like a password: never share or commit it. |
| `%LOCALAPPDATA%\DeskLightPlugin\mesh-state.json` | Sequence number and IV index. Lights reject replayed messages, so keep this file. |
| `%LOCALAPPDATA%\DeskLightPlugin\config.json` | Settings (above) |
| `%LOCALAPPDATA%\Logi\LogiPluginService\Logs\plugin_logs\DeskLight.log` | Plugin log |

## Troubleshooting

- **Orange "!" or "????" on the ring bubble:** the service marked the plugin as crashed. Restart the Logi Plugin Service (setup step 5). Don't use the service's hot reload for this plugin.
- **"Light not connected" / offline icon:** close amaran Desktop and the amaran phone app (one proxy connection at a time), make sure Bluetooth is on and the light is powered, then wait a few seconds; the plugin retries. Check `DeskLight.log` for `Mesh:` lines.
- **Nothing happens after re-pairing or resetting the light:** the keys changed. Run `dotnet run -- import` again, then restart the service.
- **The amaran app can't reach the light:** the plugin holds the Bluetooth link. Quit Logi Options+ / the plugin service while you use the app.
- **Build error about `WinRT.Runtime`:** the build deliberately deletes its own copies of `WinRT.Runtime.dll` and `Microsoft.Windows.SDK.NET.dll`, because the Logi service already loads them and a second copy breaks WinRT inside the service.

## Limits

- Windows only.
- Tested only with an amaran Verge Max. Other Sidus-mesh lights (amaran / Aputure) are likely to work for on/off, brightness and CCT, but are untested.
- The mesh sequence number is 24 bits and starts high to stay above the app's numbers. That leaves room for several hundred thousand commands.
- The pop-up appears when you click or scroll, not when the cursor merely rests on the bubble (the plugin API has no hover event).

## Credits

- [wesbos/amaran-BLE-control](https://github.com/wesbos/amaran-BLE-control) (MIT): the Bluetooth Mesh crypto and Telink `0x26` command format were ported from this project.
- [Logitech Actions SDK](https://github.com/Logitech/actions-sdk) samples (MIT): plugin project layout.
- [bitfocus/companion-module-amaran-desktop](https://github.com/bitfocus/companion-module-amaran-desktop) (MIT) inspired an earlier version that drove the amaran Desktop app.

## License

[MIT](LICENSE)
