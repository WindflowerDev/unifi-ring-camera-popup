<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/windflower-header-dark.svg">
    <img src="images/windflower-header-light.svg" alt="Windflower.tech" width="440">
  </picture>
</p>

# UniFi/Ring Camera Popup

A small Windows app that shows a live camera in the corner of your screen when [Home Assistant](https://www.home-assistant.io/) reports motion or a doorbell press. It stays on top of other windows and doesn't take focus, so it won't interrupt what you're typing or playing.

![A desktop with a live doorbell view in the bottom-right corner](images/popup-on-desktop.png)

- Appears only once live video is playing
- Stays up until motion stops, or for a set time
- Drag it anywhere, or drag a corner to resize it. It remembers where you left it
- Close button that shows when the mouse is near the top-right corner
- Optional button on each camera, such as **Open Garage** or **Unlock Door**
- Optional correction for fisheye doorbell cameras
- Works with any camera that has an RTSP stream and any Home Assistant `binary_sensor`

![Example driveway and doorbell views](images/cameras.png)

*The pictures on this page are illustrations, not real camera footage.*

> **Status:** a personal project, used on one Windows 11 PC with two UniFi cameras and a Ring doorbell. It was written with the help of Claude, an AI assistant.

## You need

- Windows 11 (Windows 10 may work, with square corners)
- Home Assistant, reachable from the PC
- An RTSP address for each camera

## Install

1. Download this repository and put the folder somewhere permanent, such as `%LOCALAPPDATA%\Programs\CameraPopup`.
2. Copy `cameras.example.json` to `cameras.json` and fill in your own cameras.
3. In Home Assistant, click your name, then **Security > Long-lived access tokens > Create token**.
4. Run `Setup.cmd`. It installs the [mpv](https://mpv.io/) player with winget, builds the app with the C# compiler included in Windows, and sets it to start when you sign in.
5. Paste the token when asked. It is encrypted for your Windows account and saved in `token.dat`.
6. Right-click the Camera Popup icon near the clock and choose a **Test**. If you don't see the icon, look behind the **^** arrow.

Windows may warn you about a script downloaded from the internet. Read `Setup.cmd` before you run it; it's short.

## Using it

- **Move:** drag the video. The next pop-up, from any camera, opens in the same place.
- **Resize:** drag any corner. The picture keeps its shape, and each camera remembers its own size.
- **Close early:** move the mouse to the top-right corner and click the X.

Right-click the tray icon for the rest:

| Menu | What it does |
|---|---|
| Test | Shows a camera for `seconds`. Its button works for real |
| Location | Nine ready-made places, from top left to bottom right |
| Reset size | Puts every camera back to the size in `cameras.json` |
| Pause pop-ups | Stops them until you turn it off or the app restarts |
| Start with Windows | Turns starting at sign-in on or off |

![The tray icon: normal, paused and not connected](images/tray-icon.png)

## Settings (`cameras.json`)

Changes apply by themselves within a few seconds.

| Setting | Meaning |
|---|---|
| `homeAssistant` | `ws://ADDRESS:8123/api/websocket`, or `wss://` if you use HTTPS |
| `seconds` | How long a pop-up stays when it's on a timer |
| `autoUpdate` | If `true`, a changed `CameraPopup.cs` is rebuilt and run automatically. Leave it `false` unless you understand that anything able to write to the folder could then run code as you |
| `name` | Shown in the tray menu |
| `stream` | The camera's RTSP address |
| `triggers` | Home Assistant `binary_sensor` entities. The pop-up opens when one goes from `off` to `on` |
| `untilMotionStops` | `true`: stay until 10 seconds after the sensor turns off, 5 minutes at most. Leave it out to use `seconds` |
| `aspect` | Width divided by height: `1.7778` for 16:9, `1.0` for square |
| `height` | Share of the screen's height, e.g. `0.25` |
| `priority` | A camera with a lower number won't replace one with a higher number |
| `startupSeconds` | Extra time allowed for a slow camera to start |
| `action` | Optional button. See [Buttons](#buttons-action) |
| `lensK1`, `lensK2` | Fisheye correction. Leave out for normal cameras |

### Buttons (`action`)

![Cameras with an Open Garage button and an Unlock Door button](images/buttons.png)

Buttons are optional. If you don't want one, or don't have a door to connect, leave `action` out and the pop-up works the same without it.

To add one, give a camera an `action`. The button appears while the mouse is over the video.

```json
"action": {
  "label": "Open Garage", "busy": "Opening...", "done": "Garage is open",
  "entity": "cover.garage_door", "service": "cover.open_cover",
  "readyState": "closed", "doneState": "open"
}
```

```json
"action": {
  "label": "Unlock Door", "busy": "Unlocking...", "done": "Door is unlocked",
  "entity": "lock.front_door", "service": "lock.unlock",
  "readyState": "locked", "doneState": "unlocked"
}
```

The button can be clicked only while the entity is in `readyState`. It turns green when the entity reaches `doneState`, and says "That didn't work" if Home Assistant refuses or nothing changes within 30 seconds. If it says "Device not found", check the spelling of `entity`.

> **Before you add one:** a single click acts right away, with no confirmation, and anyone at your unlocked PC can use it. Clicks in the first half second after the button appears are ignored, so a pop-up opening under your mouse won't set it off. Locks that need a code aren't supported.

### Fisheye correction

![The same doorbell view before and after correction](images/fisheye-correction.png)

`-0.24` and `-0.02` suited one Ring doorbell. Values closer to 0 keep more of the edges but bring back the black corners. Change them a little at a time until it looks right on your camera.

## Camera notes

- **UniFi Protect:** turn on RTSP for the camera in Protect. If the address ends in `?enableSrtp`, leave that part off.
- **Ring:** [ring-mqtt](https://github.com/tsightler/ring-mqtt) provides a stream. Expect a few seconds before video starts, because it goes through Ring's cloud. Ring doesn't report when motion ends, so don't use `untilMotionStops`.

## Games

Use borderless or windowed fullscreen. A game in true exclusive fullscreen can cover the pop-up.

## Privacy and security

- Video goes straight from the stream address to your PC. The app talks only to your cameras and your Home Assistant.
- `cameras.json` holds your camera addresses and `token.dat` holds your token. Both are in `.gitignore`. Don't share them.
- The token can do whatever your Home Assistant account can do. If you don't use buttons, consider a separate, non-administrator account for it.
- With a `ws://` address the token crosses your home network unencrypted. Use `wss://` if that matters to you.

## Remove

Run `Uninstall.cmd`, then delete the folder. It also uninstalls mpv. Delete the token in Home Assistant if nothing else uses it.

## License

Not affiliated with or endorsed by Ubiquiti, Ring or Home Assistant. Their names are used only to say what the app works with.

[MIT](LICENSE). mpv is a separate program with its own license and isn't included here.
