<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/windflower-header-dark.svg">
    <img src="images/windflower-header-light.svg" alt="Windflower.tech" width="440">
  </picture>
</p>

# UniFi/Ring Camera Popup

A small Windows app that shows a live camera in the corner of your screen when [Home Assistant](https://www.home-assistant.io/) reports motion or a doorbell press. It stays on top of other windows and doesn't take focus, so it won't interrupt what you're typing or playing.

![Demo: a doorbell pop-up over other work, the Talk, Unlock Door and Open Garage buttons, moving and resizing, and choosing people or vehicles in Settings](images/demo.gif)

[Download the demo with music](https://github.com/WindflowerDev/unifi-ring-camera-popup/raw/main/images/demo.mp4) (37 seconds, 3 MB)

- Finds your cameras, motion sensors and doorbells in Home Assistant. Nothing to type in by hand
- Appears only once live video is playing
- Pops up for any motion, or only for people or vehicles on cameras with smart detections, such as UniFi
- Stays up until motion stops, or for a set time
- Drag it anywhere, or drag a corner to resize it. It remembers where you left it
- Optional button on each camera, such as **Open Garage** or **Unlock Door**
- Optional **Talk** button, to speak through a doorbell that can talk back (Ring, Reolink, Matter). See [Talk](#talk)
- Faster video straight from UniFi Protect, if you add a UniFi key
- Optional correction for fisheye doorbell cameras

*The demo and pictures on this page are illustrations, not real camera footage.*

> **Status:** a personal project, used on one Windows 11 PC with two UniFi cameras and a Ring doorbell. It was written with the help of Claude, an AI assistant.

## You need

- Windows 11 (Windows 10 may work, with square corners)
- Home Assistant, reachable from the PC, with your cameras in it
- Optional: a UniFi Protect key, for faster video from UniFi cameras

## Install

1. Download the latest `CameraPopup-*.zip` from [Releases](../../releases/latest) and unzip it.
2. Run `Setup.cmd`. It copies the app to `%LOCALAPPDATA%\Programs\CameraPopup`, adds it to the Start menu, sets it to start when you sign in, and installs the [mpv](https://mpv.io/) video player with winget if you don't have it.
3. Settings opens. Type your Home Assistant address and an access token, then click **Test connection**. To make a token, click your name in Home Assistant, then **Security**, then **Create token**.
4. Click **Next: choose cameras**, tick the ones you want, and save.

The app lives near the clock. If you don't see its icon, look behind the **^** arrow. Right-click it, or open **Camera Popup** from the Start menu, to get back to Settings.

Windows may warn you about an app from an unknown publisher, because it isn't signed. Read `Setup.cmd` before you run it; it's short. No administrator rights are needed.

**Upgrading from 1.1:** run the new `Setup.cmd`. Your cameras, buttons and token carry over. The first time it connects, it links them to Home Assistant by itself, for faster video and previews.

## Choosing cameras

![Choose your cameras: Driveway, Garden and a possible duplicate](images/settings-choose.png)

Camera Popup lists the cameras in Home Assistant that have live video. It joins up entries that are the same camera, and finds each camera's motion sensor and doorbell from its own device. When it isn't sure whether two entries are the same camera, it asks.

## Each camera

![Camera settings for a Porch doorbell, with a preview and an Unlock Door button](images/settings-cameras.png)

| Setting | What it does |
|---|---|
| Show when | For doorbells: motion, a doorbell press, or either |
| Pop up for | For UniFi cameras (and others that spot people and cars): any motion, only people, only vehicles, or people or vehicles. Uses the camera's own smart detections in Home Assistant |
| Pop-up size | How big it opens. Dragging a corner of a pop-up changes it too |
| Flatten fisheye | Straightens a doorbell's curved picture. The preview shows the result as you move it |
| Video from | **Automatic** uses the fastest way: UniFi direct (about 0.3 seconds), then Home Assistant (1 to 3 seconds). You can also give a direct `rtsp://` address |
| Keep it open | 30 seconds, 1 minute, or until motion stops |
| Button on the video | A lock or garage door to open from the pop-up. See [Buttons](#buttons) |

**Test pop-up** shows the camera with what's on screen, saved or not. A doorbell's preview waits for you to click **Watch live**, so it isn't woken for nothing.

## Pop-ups

![Pop-up settings: a nine-spot grid, monitor, start with Windows, pause and new versions](images/settings-popups.png)

- **Move:** drag the video. The next pop-up, from any camera, opens in the same place. Or pick one of the nine spots.
- **Resize:** drag any corner. The picture keeps its shape, and each camera remembers its own size.
- **Close early:** move the mouse to the top-right corner and click the X.
- **Pause pop-ups:** also in the tray menu. The tray icon shows a yellow dot while paused.
- **Tell me about new versions:** checks GitHub once a day and shows a notice. Nothing is downloaded or installed unless you do it.

![The tray icon: normal, paused and not connected](images/tray-icon.png)

A red dot means Home Assistant can't be reached. If Home Assistant refuses the token, the app says so and doesn't try again until you enter a new one, because Home Assistant can block a PC after repeated failed logins.

## Buttons

![Cameras with an Open Garage button, and an Unlock Door button beside a Talk button](images/buttons.png)

Buttons are optional. When you choose cameras, Camera Popup may suggest a lock or garage door with a matching name. The button stays off until you check the suggestion and switch it on.

The button appears while the mouse is over the video. It can be clicked only while the door is locked or closed, turns green when it opens, and says "That didn't work" if Home Assistant refuses or nothing changes within 30 seconds.

> **Before you switch one on:** a single click acts right away, with no confirmation, and anyone at your unlocked PC can use it. It acts only on a full click, never when you grab it to drag the video, and clicks in the first half second after it appears are ignored. Locks that need a code aren't supported.

## Talk

For a camera or doorbell that can talk back, you can add a **Talk** button next to the door button. Click it to speak through the camera: it turns yellow and says **Talking**, and you hear the camera's sound. Click it again to stop.

### Which cameras can talk

Camera Popup offers Talk for any camera that Home Assistant itself can talk through. It asks Home Assistant, so new brands work as Home Assistant adds them, with no Camera Popup update needed. As of Home Assistant 2026.12:

| Brand | Talk | Notes |
|---|---|---|
| Ring doorbells | Yes | Tested with a Ring doorbell |
| Reolink | Yes | The camera must stream over RTSP (not RTMP or FLV) in the Reolink integration's options |
| Matter cameras | Yes | Cameras added to Home Assistant through Matter |
| Others (UniFi, Aqara, Hikvision and more) | Not yet | Add-ons that talk outside Home Assistant's own Talk button aren't seen by Camera Popup |

If a camera can't talk, the **Talk button** switch in Settings is greyed out and says so.

### Before you start

1. **Update Home Assistant** to 2026.11 or newer (for Ring, a recent version: support arrived after 2026.11's first release).
2. **Turn on two-way audio in Home Assistant.** It's a preview feature, off by default: open Home Assistant, then **Settings**, **System**, **Labs**, and switch on **Two-way audio**.
3. **Check it in Home Assistant** (optional): open the camera's live view in Home Assistant. If a microphone button appears there, Camera Popup can talk too. Home Assistant's own button needs HTTPS; Camera Popup's doesn't.
4. **Have a microphone and a way to hear.** A headset works best. With speakers, the camera may hear itself back.

### Switch it on

1. Open Camera Popup's **Settings**, then **Cameras**, and pick the camera.
2. Switch on **Talk button**. If it was greyed out before step 2 above, pick the camera again to recheck.
3. Set **Video from** to **Automatic** or **Home Assistant**. Talk only works when the video comes through Home Assistant's live video. A UniFi camera on **Automatic** uses UniFi's faster direct video, so pick **Home Assistant** for it.
4. Click **Save**, then **Test pop-up**. Move the mouse over the video and the **Talk** button appears.

If the button says **No microphone**, plug one in, or in Windows open **Settings**, **Privacy & security**, **Microphone** and switch on **Let desktop apps access your microphone**. Your microphone is used only while the button is yellow. Talking also stops when the pop-up closes, or after 5 minutes.

## Camera notes

- **UniFi Protect:** add the UniFi address and a key under **Connections** for the fastest video. To make a key, open UniFi, then **Settings**, **Control Plane**, **Integrations**. Without a key, video comes through Home Assistant.
- **Ring:** video comes through Home Assistant and takes a few seconds, because it goes through Ring's cloud. Ring doesn't report when motion ends, so it stays open for a set time.

## Games

Use borderless or windowed fullscreen. A game in true exclusive fullscreen can cover the pop-up.

## Privacy and security

- The app talks only to your Home Assistant, your UniFi console and your cameras, plus GitHub once a day if **Tell me about new versions** is on.
- The microphone is used only for **Talk**, only while the button is yellow, and only for a camera you switched it on for.
- Your token and UniFi key are encrypted for your Windows account and saved in `token.dat` and `unifi-key.dat`. Your settings are in `settings.json`. All stay in the app's folder. Don't share them.
- The token can do whatever your Home Assistant account can do. If you don't use buttons, consider a separate, non-administrator account for it.
- With an `http://` address the token crosses your home network unencrypted. Use `https://` if that matters to you.

## Remove

Run `Uninstall.cmd` in `%LOCALAPPDATA%\Programs\CameraPopup`. It removes the app, the encrypted token and key, and the start-up and Start menu entries, and asks before removing mpv. Delete the token in Home Assistant if nothing else uses it.

## Building it yourself

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download). `tools\Package.ps1` builds the release zip into `release\`. `dotnet test` runs the tests, and `tools\FakeHomeAssistant` is a pretend Home Assistant with made-up cameras and doors, for trying buttons safely.

## License

Not affiliated with or endorsed by Ubiquiti, Ring or Home Assistant. Their names are used only to say what the app works with.

[MIT](LICENSE). mpv is a separate program with its own license and isn't included here.
