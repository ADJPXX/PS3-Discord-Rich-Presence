# PS3 Discord Rich Presence

Display the activity of a physical PlayStation 3 on Discord. The Windows application reads the console status from webMAN MOD over the local network and publishes the activity through Discord Desktop.

## Features

- Detects the XMB, multiMAN and the running game when webMAN provides that information. Switching from the XMB to multiMAN starts a new activity timer.
- Publishes the current game title to Discord Rich Presence.
- Looks up game cover art by title ID and uses the registered `xmb` image as a fallback with the built-in Discord application.
- Reads CPU and RSX temperatures for the status window and activity when enabled.
- Reconnects to Discord and the PS3, with longer delays during extended outages.
- Shows the current activity, console address, connection states and time of the last check in a resizable desktop dashboard.

## Requirements

- Windows 10 or later on an x64 PC.
- Discord Desktop running in the same Windows session.
- A physical PS3 with webMAN MOD enabled.
- PC and PS3 on the same local network.

HEN and CFW configurations are supported when the webMAN web server is active. RPCS3 is not supported.

## Getting started

1. Find your PS3 IP address under **Settings → Network Settings → Connection Status List** on the console.
2. Download `PS3DiscordRichPresence.exe` from the [latest release](https://github.com/ADJPXX/PS3-Discord-Rich-Presence/releases).
3. Put the executable in a folder where your Windows user can create files, then run it.
4. On first launch, the app starts in the notification area and creates `PS3config.json` beside the executable. Right-click the tray icon, choose **Edit configuration**, enter your PS3 address in `Ip` and save the file as UTF-8. The app checks the file every second while it waits for valid settings.

   This example opens the dashboard once the settings are valid.

   ```json
   {
     "Ip": "192.168.1.35",
     "hidetotray": false
   }
   ```

   Only `Ip` is required. Enter the full address without `http://`, a port or a webMAN path. Use four decimal numbers without leading zeros for IPv4. IPv6 addresses are also supported.

5. Keep Discord Desktop open. On the PS3 home menu, **Overview** shows **XMB**. When Discord accepts the update, its connection card reads **Activity confirmed**.
6. Start a game. The next successful poll updates the title and, when available, its cover image.

## Configuration

Choose **Edit configuration** in the dashboard or the tray icon's right-click menu to open `PS3config.json` in Notepad. Once monitoring has started, save your edits and choose **Reconnect** in the dashboard or **Reload configuration** in the tray menu. The app stops the previous session before applying the new settings.

| Property | Default | Description |
| --- | --- | --- |
| `Ip` | Required | PS3 IP address, without a scheme, port or path. |
| `ClientId` | `1528636206638694400` | Discord application ID as a positive JSON integer. Omit this property to use the built-in application. |
| `UpdateIntervalSeconds` | `3` | Polling interval in seconds. Values below 3 are raised to 3. |
| `ReconnectIntervalSeconds` | `10` | Retry delay in seconds. Values below 10 are raised to 10. Extended PS3 outages use progressively longer delays. |
| `ShowTemperature` | `false` | Include available CPU and RSX readings in the status window and Discord activity. |
| `hidetotray` | `true` | Set to `true` to run in the notification area or `false` to show the dashboard. Older files can use `MinimizeToTray`. If both keys exist, `hidetotray` takes precedence. |
| `StartWithWindows` | `false` | Start the application at sign-in for the current Windows user. |

The application also accepts larger polling intervals, within the limit supported by .NET timers. Configuration files have a 64 KiB size limit.

## Dashboard and notification area

- **Overview** shows the latest console activity and the status of each connection. With `ShowTemperature` enabled, available CPU and RSX readings appear under the activity title.
- **Diagnostics** shows the monitor's latest report, including webMAN and Discord errors. **Copy report** copies that text to the clipboard.
- In tray mode, the monitor runs in the background, including during setup and connection errors. To open the dashboard, set `hidetotray` to `false`, save and select **Reload configuration**.
- **Exit** stops the monitor, waits for pending work to finish, releases its resources and closes the application.

If Windows cannot load a required dashboard DLL, the tray menu remains available. Choose **Reload configuration** to retry or **Exit** to close the app.

### Connection status

The app checks Discord and the PS3 independently. Hover over the tray icon or open **Diagnostics** to see the latest result. The example below shows both connections offline.

```text
Discord: ❌ Offline
PS3: ❌ Offline
```

| Connection | Overview | Tray tooltip and Diagnostics |
| --- | --- | --- |
| Discord connected or PS3 activity detected | Online | ✅ Online |
| Discord disconnected or PS3 unreachable | ❌ Offline | ❌ Offline |
| PS3 responded without a usable webMAN reading | Status unavailable | Responded, no webMAN status |

A warning can take priority over the connection summary in the tray tooltip. **Diagnostics** keeps the connection details and any warning together.

The PS3 status changes on the first failed check. The app keeps the last Discord activity through four consecutive failed readings. On the fifth, it asks Discord to clear the activity if connected. It retries until Discord confirms removal or a valid PS3 reading arrives.

## Troubleshooting

### The PS3 shows “❌ Offline”

From the same PC, open `http://<PS3-IP>/cpursx.ps3` in a browser, replacing `<PS3-IP>` with the address in `PS3config.json`. The app requests that webMAN endpoint directly and allows 12 seconds for the response.

- If the browser also times out, check the IP address, local network and webMAN web server.
- If the browser shows the webMAN page but the app times out, check per-application VPN routing. A WireSock rule containing `Discord` can also match `PS3DiscordRichPresence.exe`. Add only the PS3 IPv4 address to that VPN profile's excluded IPs, using `/32` for one address, then reapply the profile. See [WireSock's excluded IP settings](https://wiresock.net/documentation/wiresock-secure-connect/advanced-parameters.html#disallowedips-optional).

### The PS3 responds, but webMAN status is unavailable

Open **Diagnostics** to see the HTTP error, body timeout or unrecognized page detail. Confirm that `/cpursx.ps3` displays the webMAN status page.

### Discord shows “❌ Offline”

Open Discord Desktop in the same Windows session as the monitor. Use the IPC message in **Diagnostics** to distinguish a missing Discord pipe, access denied and a rejected handshake. If you configured a custom `ClientId`, verify it or remove that property to use the default application.

### Discord confirmed the activity, but others cannot see it

Check Discord's Activity Sharing settings and who is allowed to view the activity. The local acknowledgement confirms that Discord accepted the update from this application. It does not control your account's sharing preferences. See [Discord Activity Sharing](https://support.discord.com/hc/en-us/articles/7931156448919-Activity-Sharing-on-Discord-FAQ).

### A game appears as “Unknown”

The app detected a game, but webMAN did not provide a recognized game title in the status page. Include the title ID and relevant webMAN status details when reporting the issue.

### Cover art is missing

The app looks up cover art on GameTDB by the title ID. Temporary lookup failures and missing regional covers use the registered fallback image when one is configured.

## Build and tests

The project targets .NET 10. The dashboard uses WPF. The tray icon and its right-click menu use Windows Forms so that opening the menu does not require a WPF rendering window. Run the following commands from the repository root on Windows with the .NET 10 SDK installed.

```powershell
dotnet restore .\PS3DiscordRichPresence.sln
dotnet test .\PS3DiscordRichPresence.sln -c Release --no-restore
```

The xUnit suite uses temporary configuration files, simulated HTTP responses, NSubstitute, local named pipes and the desktop UI. It checks offline and mixed connection states, invalid webMAN readings, repeated tray menu openings, dashboard recovery, reloading and shutdown. The release workflow runs the suite before publishing a self-contained, single-file `win-x64` executable. End users do not need to install the .NET runtime separately.

## Contributing

Bug reports and pull requests are welcome. For connection reports, include the messages from **Diagnostics**, the browser result for `/cpursx.ps3` and the PS3 title ID if available.

## License

This project is licensed under the [MIT License](LICENSE).
